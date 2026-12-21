using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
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
    /// The royalty and evolving rules on a rewrite read the stored body's features once and keep them by the body's
    /// digest: a rewrite refused again and again (the owner's own, with no fee) runs the stored body once, not once per
    /// attempt. Only a read that finished is kept, only for timeless code, and while a transaction is judged under the read
    /// budget only a read made within a budget is taken. From Globals.RewriteRuleTypesHeight the two rules judge only the
    /// transaction types the function dispatch checks. The tests drive VerifyTX, except where they look at what one rule
    /// reads or at the read scope's state, which call the rule itself; the stored body's runs are counted as it is
    /// decompiled.
    /// </summary>
    [Collection("DbContextSequential")]
    public class RewriteStoredReadOnceTests : IDisposable
    {
        private const long Gate = 8_000_000;
        private const string RoyaltyRefusal = "A contract's Royalty feature cannot be changed after creation";
        private const string BudgetRefusal = "Contract code costs more to read than a contract may: ";
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly Block _priorLastBlock = Globals.LastBlock;
        private readonly long _priorRoyaltyRules = Globals.RoyaltyRewriteRulesHeight;
        private readonly long _priorEvolveRules = Globals.EvolveRulesHeight;
        private readonly long _priorBudget = Globals.StoredReadBudgetHeight;
        private readonly long _priorReadLimits = Globals.ContractReadLimitsHeight;
        private readonly long _priorRunLimits = Globals.ContractRunLimitsHeight;
        private readonly long _priorTypes = Globals.RewriteRuleTypesHeight;
        private readonly Action<string>? _priorDecompileHook = SmartContractMain.DecompileForTests;
        private readonly int _priorMaxKept = LedgerIntegrityRules.MaxStoredFeatureReads;
        private readonly (PrivateKey Key, string Pub, string Address) _minter = NewKey();
        private readonly (PrivateKey Key, string Pub, string Address) _owner = NewKey();
        private readonly (PrivateKey Key, string Pub, string Address) _stranger = NewKey();
        private readonly Dictionary<string, int> _decompiles = new(StringComparer.Ordinal);

        public RewriteStoredReadOnceTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"rewrite_read_once_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
            Globals.RoyaltyRewriteRulesHeight = 1000;
            Globals.EvolveRulesHeight = 1000;
            Globals.ContractReadLimitsHeight = Gate - 1_000;
            Globals.ContractRunLimitsHeight = Gate - 1_000;
            Globals.StoredReadBudgetHeight = Gate;
            Globals.RewriteRuleTypesHeight = Gate;
            Globals.LastBlock = new Block { Height = Gate - 2 };
            LedgerIntegrityRules.ForgetStoredFeatureReads();
            SmartContractMain.DecompileForTests = text => { lock (_decompiles) _decompiles[text] = _decompiles.GetValueOrDefault(text) + 1; };
            foreach (var account in new[] { _minter, _owner, _stranger })
                StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = account.Address, Balance = 1000M, Nonce = 0 });
        }

        public void Dispose()
        {
            SmartContractMain.DecompileForTests = _priorDecompileHook;
            LedgerIntegrityRules.MaxStoredFeatureReads = _priorMaxKept;
            LedgerIntegrityRules.ForgetStoredFeatureReads();
            Globals.RoyaltyRewriteRulesHeight = _priorRoyaltyRules;
            Globals.EvolveRulesHeight = _priorEvolveRules;
            Globals.StoredReadBudgetHeight = _priorBudget;
            Globals.ContractReadLimitsHeight = _priorReadLimits;
            Globals.ContractRunLimitsHeight = _priorRunLimits;
            Globals.RewriteRuleTypesHeight = _priorTypes;
            Globals.LastBlock = _priorLastBlock;
            try { DbContext.CloseDB(); } catch { }
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private static (PrivateKey Key, string Pub, string Address) NewKey()
        {
            var key = new PrivateKey("secp256k1");
            var pub = "04" + Convert.ToHexString(key.publicKey().toString()).ToLowerInvariant();
            return (key, pub, AccountData.GetHumanAddress(pub));
        }

        private static string NewUid() => Guid.NewGuid().ToString("N") + ":" + TimeUtil.GetTime();
        private static void TipBelowGate() => Globals.LastBlock = new Block { Height = Gate - 2 };
        private static void TipAtGate() => Globals.LastBlock = new Block { Height = Gate - 1 };
        private int Reads(string body) { lock (_decompiles) return _decompiles.GetValueOrDefault(body); }

        private SmartContractFeatures Royalty(decimal amount = 0.05M) => new SmartContractFeatures
        {
            FeatureName = FeatureName.Royalty,
            FeatureFeatures = JObject.FromObject(new RoyaltyFeature { RoyaltyType = RoyaltyType.Percent, RoyaltyAmount = amount, RoyaltyPayToAddress = _minter.Address }),
        };

        /// <summary>A body with a royalty to the minter and the Evolving feature.</summary>
        private string Evolving(string uid, string description, decimal royalty = 0.05M) => VbtcTestContracts.BuildContractData(uid, _minter.Address, new List<SmartContractFeatures>
        {
            Royalty(royalty),
            new SmartContractFeatures
            {
                FeatureName = FeatureName.Evolving,
                FeatureFeatures = JArray.FromObject(new[]
                {
                    new EvolvingFeature { EvolutionState = 1, Name = "one", Description = "first" },
                    new EvolvingFeature { EvolutionState = 2, Name = "two", Description = "second" },
                }),
            },
        }, description: description);

        /// <summary>A timeless royalty contract whose feature list doubles itself eight times: 256 entries, more runs than a read's budget allows.</summary>
        private string Grown(string uid)
        {
            var source = NEW29_ContractCodeTests.Source(VbtcTestContracts.BuildContractData(uid, _minter.Address, new List<SmartContractFeatures> { Royalty() }, name: "Grown")).Replace("\r\n", "\n");
            var at = source.IndexOf("let Features = ", StringComparison.Ordinal);
            Assert.True(at >= 0);
            var end = source.IndexOf('\n', at);
            var features = "var Features = \"1\"\n" + string.Concat(Enumerable.Repeat("Features = Features + \":\" + Features\n", 8));
            return NEW29_ContractCodeTests.Body(source.Substring(0, at) + features + source.Substring(end + 1));
        }

        private string Stored(string uid, string body)
        {
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
            {
                SmartContractUID = uid, ContractData = body, MinterAddress = _minter.Address, OwnerAddress = _owner.Address, IsLocked = false, Nonce = 0,
            });
            return body;
        }

        private static Transaction Call(string function, string uid, string? body, (PrivateKey Key, string Pub, string Address) sender, string to,
            TransactionType type = TransactionType.NFT_TX, decimal amount = 0M)
        {
            var call = body == null
                ? JsonConvert.SerializeObject(new[] { new { Function = function, ContractUID = uid, MD5List = "NA", ToAddress = to } })
                : JsonConvert.SerializeObject(new[] { new { Function = function, ContractUID = uid, Data = body, MD5List = "NA", ToAddress = to } });
            var tx = new Transaction
            {
                FromAddress = sender.Address, ToAddress = to, Amount = amount, Fee = 0.00000100M, Nonce = 0,
                Timestamp = TimeUtil.GetTime(), TransactionType = type, Data = call,
            };
            tx.Fee = FeeCalcService.CalculateTXFee(tx);
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, sender.Key, sender.Pub);
            return tx;
        }

        private static Task<(bool, string)> Admit(Transaction tx) => TransactionValidatorService.VerifyTX(tx);
        private static Task<(bool, string)> InBlock(Transaction tx, long height) =>
            TransactionValidatorService.VerifyTX(tx, blockVerify: true, blockHeight: height, blockTimestamp: TimeUtil.GetTime());

        // ── One stored read for a rewrite refused again and again ───────────────────────────────────────────────

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task TheOwnersRefusedEmptyUpdate_ReadsTheStoredBodyOnce_NotOncePerAttempt(bool underTheBudget)
        {
            var uid = NewUid();
            var stored = Stored(uid, Evolving(uid, "first"));
            Assert.Equal("it calls string()", LedgerIntegrityRules.NotTimelessBecause(stored)); // a conversion: its features are kept all the same
            if (underTheBudget) TipAtGate(); else TipBelowGate();

            var (ok, why) = await Admit(Call("Update()", uid, "", _owner, _owner.Address));
            Assert.False(ok);
            Assert.StartsWith(RoyaltyRefusal, why);
            var first = Reads(stored);
            Assert.True(first > 0);

            for (var attempt = 0; attempt < 4; attempt++)
            {
                var (okAgain, whyAgain) = await Admit(Call("Update()", uid, "", _owner, _owner.Address));
                Assert.False(okAgain, $"attempt {attempt}");
                Assert.Equal(why, whyAgain);
            }
            Assert.Equal(first, Reads(stored));

            // In a block at the next height (the same height handed to the code) the answer kept at admission is the one used.
            var (okBlock, whyBlock) = await InBlock(Call("Update()", uid, "", _owner, _owner.Address), Globals.LastBlock.Height + 1);
            Assert.False(okBlock);
            Assert.Equal(why, whyBlock);
            Assert.Equal(first, Reads(stored));
        }

        [Fact]
        public async Task ARepeatedEvolve_ReadsTheStoredBodyNoMore_ForEitherItsRoyaltyOrItsEvolvingFeature()
        {
            var uid = NewUid();
            var stored = Stored(uid, Evolving(uid, "first"));
            TipAtGate();

            var (ok, why) = await Admit(Call("Evolve()", uid, Evolving(uid, "second"), _minter, _owner.Address));
            Assert.True(ok, why);
            var first = Reads(stored);
            var (okAgain, whyAgain) = await Admit(Call("Evolve()", uid, Evolving(uid, "third"), _minter, _owner.Address));
            Assert.True(okAgain, whyAgain);
            Assert.Equal(first, Reads(stored));
        }

        // ── What is never kept ──────────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// A read the budget stops answers "no royalty" to the rule that caught it, and the stop refuses the transaction. At
        /// admission the stop is kept a short while (RefusedReadSeconds): the same stop refuses again without reading the body,
        /// where each refused call read it in full. In a block it is never kept: each judgment reads the body again. The answer
        /// of a read made without a budget is kept for reads without one, but does not stand in for a read under the budget.
        /// </summary>
        [Fact]
        public async Task AStoppedRead_IsKeptBrieflyAtAdmissionOnly_AndAnAnswerReadWithoutABudgetIsNotTakenUnderIt()
        {
            var uid = NewUid();
            var stored = Stored(uid, Grown(uid));
            Assert.True(LedgerIntegrityRules.ContractCodeIsTimeless(stored));
            var update = Call("Update()", uid, "", _owner, _owner.Address);

            for (var attempt = 1; attempt <= 2; attempt++)
            {
                using var scope = Trillium.ContractReadScope.Begin(Gate);
                LedgerIntegrityRules.RoyaltyUnchangedByRewrite(update, Gate);
                Assert.StartsWith("Reading the code ", scope.Stopped);           // refused both times
                Assert.Equal(1, Reads(stored));                                    // read once
            }
            for (var attempt = 1; attempt <= 2; attempt++)
            {
                using var clock = ContractClock.ForBlock(TimeUtil.GetTime(), Gate);  // in a block: read every time
                using var scope = Trillium.ContractReadScope.Begin(Gate);
                LedgerIntegrityRules.RoyaltyUnchangedByRewrite(update, Gate);
                Assert.StartsWith("Reading the code ", scope.Stopped);
                Assert.Equal(1 + attempt, Reads(stored));
            }

            // Without a budget the read finishes, and is kept for reads without one ...
            Assert.StartsWith(RoyaltyRefusal, LedgerIntegrityRules.RoyaltyUnchangedByRewrite(update, Gate - 1));
            Assert.StartsWith(RoyaltyRefusal, LedgerIntegrityRules.RoyaltyUnchangedByRewrite(update, Gate - 1));
            Assert.Equal(4, Reads(stored));

            // ... but under the budget in a block the body is read again, and stopped again.
            using (var clock = ContractClock.ForBlock(TimeUtil.GetTime(), Gate))
            using (var scope = Trillium.ContractReadScope.Begin(Gate))
            {
                LedgerIntegrityRules.RoyaltyUnchangedByRewrite(update, Gate);
                Assert.StartsWith("Reading the code ", scope.Stopped);
                Assert.Equal(5, Reads(stored));
            }

            // Through VerifyTX: refused by the budget on every attempt, at admission and in a block. Every rule that reads the
            // body (whether it is a vault's, before its royalty) takes the kept stop at admission: the body is read at most
            // once at admission over all the attempts, and in a block on each one.
            TipAtGate();
            long admissionReads = 0;
            for (var attempt = 0; attempt < 3; attempt++)
            {
                var before = Reads(stored);
                var (ok, why) = await Admit(Call("Update()", uid, "", _owner, _owner.Address));
                Assert.False(ok, $"attempt {attempt}");
                Assert.StartsWith(BudgetRefusal, why);
                admissionReads += Reads(stored) - before;
                Assert.True(admissionReads <= 1, $"read {admissionReads} times at admission by attempt {attempt}");
                before = Reads(stored);
                var (okBlock, whyBlock) = await InBlock(Call("Update()", uid, "", _owner, _owner.Address), Gate);
                Assert.False(okBlock, $"attempt {attempt} in a block");
                Assert.StartsWith(BudgetRefusal, whyBlock);
                Assert.True(Reads(stored) > before, $"not read in a block on attempt {attempt}");
            }
        }

        /// <summary>
        /// Code that calls something outside it besides the clock (a random number here) may answer differently on another
        /// node or later, so its features are read every time, as before. (Code whose one outside call is the clock is kept
        /// per block clock: AClockOnlyBody_IsReadOncePerBlockClockInABlock_AndOncePerSecondAtAdmission.)
        /// </summary>
        [Fact]
        public async Task AStoredBodyThatIsNotTimeless_IsReadEachTime()
        {
            var uid = NewUid();
            var source = NEW29_ContractCodeTests.Source(Evolving(uid, "first")).Replace("\r\n", "\n");
            var stored = Stored(uid, NEW29_ContractCodeTests.Body(source + "\nfunction Roll() : int {\n return rand(5)\n}\n"));
            Assert.False(LedgerIntegrityRules.ContractCodeIsTimeless(stored));
            TipAtGate();

            var (ok, why) = await Admit(Call("Update()", uid, "", _owner, _owner.Address));
            Assert.False(ok);
            Assert.StartsWith(RoyaltyRefusal, why);
            var first = Reads(stored);
            for (var attempt = 1; attempt <= 2; attempt++)
            {
                var (okAgain, whyAgain) = await Admit(Call("Update()", uid, "", _owner, _owner.Address));
                Assert.False(okAgain);
                Assert.Equal(why, whyAgain);
                Assert.Equal(first + attempt, Reads(stored));
            }
        }

        // ── Honest rewrites ─────────────────────────────────────────────────────────────────────────────────────

        [Fact]
        public async Task HonestRewritesStillPass_AndAChangedRoyaltyIsStillRefused_WithTheStoredReadKept()
        {
            var uid = NewUid();
            var stored = Stored(uid, Evolving(uid, "first"));
            TipAtGate();

            var (okUpdate, whyUpdate) = await Admit(Call("Update()", uid, Evolving(uid, "updated"), _owner, _owner.Address));
            Assert.True(okUpdate, whyUpdate);
            // (A transfer carries the stored body itself, which the carried-body rules read as the transfer's own.)
            var (okTransfer, whyTransfer) = await Admit(Call("Transfer()", uid, stored, _owner, _stranger.Address));
            Assert.True(okTransfer, whyTransfer);
            var first = Reads(stored);
            var (okEvolve, whyEvolve) = await InBlock(Call("Evolve()", uid, Evolving(uid, "second"), _minter, _owner.Address), Gate);
            Assert.True(okEvolve, whyEvolve);

            var (okRaised, whyRaised) = await Admit(Call("Update()", uid, Evolving(uid, "raised", royalty: 0.5M), _owner, _owner.Address));
            Assert.False(okRaised);
            Assert.Equal($"{RoyaltyRefusal} (stored: 0.05 to {_minter.Address}; carried: 0.5 to {_minter.Address}).", whyRaised);
            var (okFlat, whyFlat) = await Admit(Call("Evolve()", uid, VbtcTestContracts.BuildContractData(uid, _minter.Address, new List<SmartContractFeatures> { Royalty() }, description: "flat"), _minter, _owner.Address));
            Assert.False(okFlat);
            Assert.Equal("An evolution carries the contract's whole body, Evolving feature included.", whyFlat);
            Assert.Equal(first, Reads(stored));
        }

        [Fact]
        public async Task AnEvolveOfAContractWithoutTheEvolvingFeature_IsStillRefused_WhenItsFeaturesAreKept()
        {
            var uid = NewUid();
            var stored = Stored(uid, VbtcTestContracts.BuildContractData(uid, _minter.Address, new List<SmartContractFeatures> { Royalty() }, description: "plain"));
            TipAtGate();
            var (ok, why) = await Admit(Call("Evolve()", uid, Evolving(uid, "second"), _minter, _owner.Address));
            Assert.False(ok);
            Assert.Equal("Only a contract with the Evolving feature can be evolved or devolved.", why);
            var first = Reads(stored);
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var (okAgain, whyAgain) = await Admit(Call("Evolve()", uid, Evolving(uid, "second"), _minter, _owner.Address));
                Assert.False(okAgain);
                Assert.Equal(why, whyAgain);
            }
            Assert.Equal(first, Reads(stored));
        }

        // ── The transaction types the rules judge ───────────────────────────────────────────────────────────────

        /// <summary>
        /// Below the gate the royalty rule judged a rewrite named in any transaction type, reading the named contract's
        /// stored body for it; from the gate it and the evolving rule judge only the types the function dispatch checks.
        /// </summary>
        [Fact]
        public void TheRewriteRules_JudgeOnlyTheDispatchsTypes_FromTheGate()
        {
            var uid = NewUid();
            var stored = Stored(uid, Evolving(uid, "first"));
            var payment = Call("Transfer()", uid, null, _stranger, _stranger.Address, TransactionType.TX, amount: 0.5M);
            var vaultEvolve = Call("Evolve()", uid, "", _minter, _owner.Address, TransactionType.VBTC_V2_CONTRACT_CREATE);

            Assert.StartsWith(RoyaltyRefusal, LedgerIntegrityRules.RoyaltyUnchangedByRewrite(payment, Gate - 1));
            Assert.Equal("An evolution carries the contract's whole body, Evolving feature included.", LedgerIntegrityRules.EvolutionNeedsAnEvolvingContract(vaultEvolve, Gate - 1));
            Assert.Equal(1, Reads(stored));

            LedgerIntegrityRules.ForgetStoredFeatureReads();
            foreach (var height in new[] { Gate, Gate + 10 })
            {
                Assert.Null(LedgerIntegrityRules.RoyaltyUnchangedByRewrite(payment, height));
                Assert.Null(LedgerIntegrityRules.RoyaltyUnchangedByRewrite(vaultEvolve, height));
                Assert.Null(LedgerIntegrityRules.EvolutionNeedsAnEvolvingContract(vaultEvolve, height));
            }
            Assert.Equal(1, Reads(stored)); // not read for them

            // A dispatched type is judged on both sides of the gate.
            var update = Call("Update()", uid, "", _owner, _owner.Address);
            var evolve = Call("Evolve()", uid, "", _minter, _owner.Address);
            foreach (var height in new[] { Gate - 1, Gate })
            {
                Assert.StartsWith(RoyaltyRefusal, LedgerIntegrityRules.RoyaltyUnchangedByRewrite(update, height));
                Assert.Equal("An evolution carries the contract's whole body, Evolving feature included.", LedgerIntegrityRules.EvolutionNeedsAnEvolvingContract(evolve, height));
            }
        }

        /// <summary>A plain payment whose Data names a rewrite is applied as a payment and nothing else: from the gate the royalty rule no longer refuses it.</summary>
        [Fact]
        public async Task APlainPaymentNamingARewrite_IsNoLongerRefusedByTheRoyaltyRule_FromTheGate()
        {
            var uid = NewUid();
            Stored(uid, Evolving(uid, "first"));
            var payment = Call("Transfer()", uid, null, _stranger, _stranger.Address, TransactionType.TX, amount: 0.5M);

            TipBelowGate();
            var (okBelow, whyBelow) = await Admit(payment);
            Assert.False(okBelow);
            Assert.StartsWith(RoyaltyRefusal, whyBelow);
            var (okBlockBelow, whyBlockBelow) = await InBlock(payment, Gate - 1);
            Assert.False(okBlockBelow);
            Assert.StartsWith(RoyaltyRefusal, whyBlockBelow);

            TipAtGate();
            var (ok, why) = await Admit(payment);
            Assert.True(ok, why);
            var (okBlock, whyBlock) = await InBlock(payment, Gate);
            Assert.True(okBlock, whyBlock);
        }

        /// <summary>A vault creation carrying a rewrite instead of a Mint() is refused, and from the gate by its own rules, not by the rewrite rules.</summary>
        [Theory]
        [InlineData("Update()")]
        [InlineData("Evolve()")]
        public async Task AVaultCreationNamingARewrite_IsStillRefused_FromTheGate(string function)
        {
            var uid = NewUid();
            Stored(uid, Evolving(uid, "first"));
            var creation = Call(function, uid, "", _minter, _owner.Address, TransactionType.VBTC_V2_CONTRACT_CREATE);

            TipBelowGate();
            var (okBelow, whyBelow) = await Admit(creation);
            Assert.False(okBelow);
            Assert.StartsWith(RoyaltyRefusal, whyBelow);

            TipAtGate();
            // The creation rules judge the body it carries (here none), and the creation branch takes Mint() only.
            const string refusal = "A vBTC V2 vault's contract code must read the same on every node at every time: it is empty.";
            var (ok, why) = await Admit(creation);
            Assert.False(ok);
            Assert.Equal(refusal, why);
            var (okBlock, whyBlock) = await InBlock(creation, Gate);
            Assert.False(okBlock);
            Assert.Equal(refusal, whyBlock);
        }

        // ── What a kept answer is taken for ─────────────────────────────────────────────────────────────────────

        /// <summary>
        /// A block below Globals.ContractRunLimitsHeight reads with no limit on each run. Its answer is not taken by a read
        /// with the limits (admission, a later block), which reads the body itself, and keeps that answer.
        /// </summary>
        [Fact]
        public async Task AnAnswerReadWithoutRunLimits_IsNotTakenByAReadWithThem()
        {
            var uid = NewUid();
            var stored = Stored(uid, Evolving(uid, "first"));
            var update = Call("Update()", uid, "", _owner, _owner.Address);

            var (okOld, whyOld) = await InBlock(update, Globals.ContractRunLimitsHeight - 1);
            Assert.False(okOld);
            Assert.StartsWith(RoyaltyRefusal, whyOld);
            var unlimited = Reads(stored);

            TipBelowGate();
            var (ok, why) = await Admit(update);
            Assert.False(ok);
            Assert.Equal(whyOld, why);
            var limited = Reads(stored);
            Assert.True(limited > unlimited, "admission reads the body again, with the run limits");

            var (okAgain, _) = await Admit(update);
            Assert.False(okAgain);
            var (okOldAgain, _) = await InBlock(update, Globals.ContractRunLimitsHeight - 1); // a stricter read's answer serves it
            Assert.False(okOldAgain);
            Assert.Equal(limited, Reads(stored));
        }

        /// <summary>
        /// A contract that evolves at block heights is handed the chain height while it is read. Its answer is taken only
        /// at the height it was handed: once the tip moves the body is read again.
        /// </summary>
        [Fact]
        public async Task AnAnswerReadAtOneHeight_IsReadAgainOnceTheTipMoves()
        {
            var uid = NewUid();
            var stored = Stored(uid, VbtcTestContracts.BuildContractData(uid, _minter.Address, new List<SmartContractFeatures>
            {
                Royalty(),
                new SmartContractFeatures
                {
                    FeatureName = FeatureName.Evolving,
                    FeatureFeatures = JArray.FromObject(new[]
                    {
                        new EvolvingFeature { EvolutionState = 1, Name = "one", Description = "first", IsDynamic = true, EvolveBlockHeight = 10 },
                        new EvolvingFeature { EvolutionState = 2, Name = "two", Description = "second", IsDynamic = true, EvolveBlockHeight = 20 },
                    }),
                },
            }, description: "dynamic"));
            Assert.DoesNotContain(LedgerIntegrityRules.ClockBuiltin, NEW29_ContractCodeTests.Source(stored));
            var update = Call("Update()", uid, "", _owner, _owner.Address);

            TipBelowGate();
            var mark = ContractClock.HeightMark;
            var (ok, why) = await Admit(update);
            Assert.False(ok);
            Assert.StartsWith(RoyaltyRefusal, why);
            Assert.NotNull(ContractClock.HeightHandedSince(mark)); // it was handed the height
            var first = Reads(stored);
            await Admit(update);
            Assert.Equal(first, Reads(stored));

            Globals.LastBlock = new Block { Height = Gate - 3 };
            var (okMoved, whyMoved) = await Admit(update);
            Assert.False(okMoved);
            Assert.Equal(why, whyMoved);
            Assert.True(Reads(stored) > first, "read again at the new height");
        }

        [Fact]
        public void TheKeptAnswersAreBounded_InTwoGenerations()
        {
            LedgerIntegrityRules.MaxStoredFeatureReads = 2;
            var calls = Enumerable.Range(0, 5).Select(_ =>
            {
                var uid = NewUid();
                return (Body: Stored(uid, Evolving(uid, "first")), Update: Call("Update()", uid, "", _owner, _owner.Address));
            }).ToList();
            foreach (var call in calls)
                Assert.StartsWith(RoyaltyRefusal, LedgerIntegrityRules.RoyaltyUnchangedByRewrite(call.Update, Gate - 1));
            // Two generations of two: the first two were dropped when the fifth came in, the third and fourth are still kept.
            Assert.StartsWith(RoyaltyRefusal, LedgerIntegrityRules.RoyaltyUnchangedByRewrite(calls[0].Update, Gate - 1));
            Assert.StartsWith(RoyaltyRefusal, LedgerIntegrityRules.RoyaltyUnchangedByRewrite(calls[2].Update, Gate - 1));
            Assert.Equal(2, Reads(calls[0].Body));
            Assert.Equal(1, Reads(calls[2].Body));
        }

        /// <summary>A body's timeless verdict is worked out from its text once, whoever asks: a parse, not one per call.</summary>
        [Fact]
        public void ATimelessVerdict_IsParsedOncePerBody()
        {
            var uid = NewUid();
            var body = Evolving(uid, "verdict " + uid);
            var before = LedgerIntegrityRules.TimelessParses;
            for (var i = 0; i < 5; i++) Assert.False(LedgerIntegrityRules.ContractCodeIsTimeless(body));
            Assert.False(LedgerIntegrityRules.ContractCodeIsTimeless(body, LedgerIntegrityRules.BodyDigest(body)));
            Assert.Equal(1, LedgerIntegrityRules.TimelessParses - before);
        }

        /// <summary>
        /// A body whose one outside call is the clock is read once per block clock in a block (its features are the same for
        /// the same clock; two blocks with different times each read it), and at admission once per second of the node's
        /// clock: kept for the tip, a date passing before the next block left an old answer; read every time, each refused
        /// rewrite re-read it.
        /// </summary>
        [Fact]
        public async Task AClockOnlyBody_IsReadOncePerBlockClockInABlock_AndOncePerSecondAtAdmission()
        {
            var uid = NewUid();
            var source = NEW29_ContractCodeTests.Source(Evolving(uid, "clock")).Replace("\r\n", "\n");
            var body = Stored(uid, NEW29_ContractCodeTests.Body(source + "\nfunction Clock() : bool\n{\n   return dateProc(\"1\")\n}\n"));
            Assert.False(LedgerIntegrityRules.ContractCodeIsTimeless(body));
            TipAtGate();
            var from = TimeUtil.GetTime();
            for (var i = 0; i < 5; i++)
            {
                var (ok, why) = await Admit(Call("Update()", uid, "", _owner, _owner.Address));
                Assert.False(ok);
                Assert.StartsWith(RoyaltyRefusal, why);
            }
            var seconds = TimeUtil.GetTime() - from + 1;                                   // the seconds of the node's clock the five spanned
            var atAdmission = Reads(body);
            Assert.InRange(atAdmission, 1, Math.Min(5, seconds));                          // once per second of the node's clock

            var update = Call("Update()", uid, "", _owner, _owner.Address);
            var t = TimeUtil.GetTime();
            foreach (var time in new[] { t, t, t + 600 })
            {
                var (ok, why) = await TransactionValidatorService.VerifyTX(update, blockVerify: true, blockHeight: Gate, blockTimestamp: time);
                Assert.False(ok);
                Assert.StartsWith(RoyaltyRefusal, why);
            }
            Assert.Equal(atAdmission + 2, Reads(body));                                    // then one read per block time
        }

        // ── The block's carried-body read work ─────────────────────────────────────────────────────────────────

        /// <summary>
        /// From ContractBlockReadBudgetHeight the read work of the bodies a block's transactions carry is counted, each
        /// transaction once as it is judged: a block sums them (as both block loops open a ContractReadWork), and one that
        /// carries more than a block may hold is refused; below the height nothing is refused for it. The producer takes
        /// transactions while the sum stays within nine tenths of the cap, and leaves a cut sender's later ones out too.
        /// </summary>
        [Fact]
        public async Task FromTheHeight_ABlocksCarriedBodyReads_AreCountedAndCapped()
        {
            var prior = (Globals.ContractBlockReadBudgetHeight, Globals.MaxBlockContractReadWork);
            try
            {
                TipAtGate();
                var uids = Enumerable.Range(0, 3).Select(_ => NewUid()).ToList();
                foreach (var uid in uids) Stored(uid, Evolving(uid, "first"));
                var rewrites = uids.Select(uid => Call("Update()", uid, Evolving(uid, "second"), _owner, _owner.Address)).ToList();

                // Each judged alone, then the three as a block's loop judges them: the block's sum is theirs.
                var each = new List<long>();
                foreach (var tx in rewrites)
                {
                    using var alone = VerifiedXCore.Trillium.ContractReadWork.Begin();
                    var (ok, why) = await InBlock(tx, Gate);
                    Assert.True(ok, why);
                    each.Add(alone.Units);
                }
                Assert.All(each, u => Assert.True(u > 0));
                // Each body counts for every read it gets in validation and apply, not the one judged here alone.
                Assert.All(each, u => Assert.Equal(0, u % LedgerIntegrityRules.CarriedBodyReads));
                using (var block = VerifiedXCore.Trillium.ContractReadWork.Begin())
                {
                    foreach (var tx in rewrites) Assert.True((await InBlock(tx, Gate)).Item1);
                    Assert.Equal(each.Sum(), block.Units);
                    // Past the cap the block is refused at the height, not below it.
                    Globals.ContractBlockReadBudgetHeight = Gate;
                    Globals.MaxBlockContractReadWork = each.Sum() - 1;
                    Assert.StartsWith(LedgerIntegrityRules.CarriedReadOverBudget, LedgerIntegrityRules.CarriedReadOverBlockBudget(block.Units, Gate));
                    Assert.Null(LedgerIntegrityRules.CarriedReadOverBlockBudget(block.Units, Gate - 1));
                }

                // One transaction carrying more than a whole block may hold: refused at the height, at admission and in a block.
                Globals.MaxBlockContractReadWork = each[0] - 1;
                var (admitted, admitWhy) = await Admit(rewrites[0]);
                Assert.False(admitted);
                Assert.StartsWith(LedgerIntegrityRules.CarriedReadOverBudget, admitWhy);
                var (inBlock, inBlockWhy) = await InBlock(rewrites[0], Gate);
                Assert.False(inBlock);
                Assert.StartsWith(LedgerIntegrityRules.CarriedReadOverBudget, inBlockWhy);
                Globals.ContractBlockReadBudgetHeight = Gate + 1;
                Assert.True((await InBlock(rewrites[0], Gate)).Item1);                     // below the height: as before

                // The producer: room for two of the three within nine tenths; a sender left out has its later ones left out.
                Globals.ContractBlockReadBudgetHeight = Gate;
                Globals.MaxBlockContractReadWork = (each[0] + each[1]) * 10 / 9 + 10;
                var plain = new Transaction { FromAddress = _owner.Address, Hash = "later", TransactionType = TransactionType.TX, Data = null };
                var kept = LedgerIntegrityRules.WithinContractReadBudget(rewrites.Append(plain).ToList(), Gate);
                Assert.Equal(new[] { rewrites[0].Hash, rewrites[1].Hash }, kept.Select(t => t.Hash));
                Assert.Equal(rewrites, LedgerIntegrityRules.WithinContractReadBudget(rewrites, Gate - 1));    // below the height: all

                // A body under a key spelled with escapes is read, and counted, as validation reads it.
                var escaped = new Transaction { FromAddress = _stranger.Address, Hash = "escaped", TransactionType = rewrites[0].TransactionType, Data = rewrites[0].Data.Replace("\"Data\"", "\"\\u0044ata\"") };
                Assert.DoesNotContain("\"Data\"", escaped.Data);
                var priorSpelling = Globals.ContractBodyKeySpellingHeight;
                Globals.ContractBodyKeySpellingHeight = Gate;                                // as blocks read the key from its height
                try
                {
                    Globals.MaxBlockContractReadWork = each[0] * 10 / 9 - 10;               // nine tenths of it: less than one body
                    Assert.Empty(LedgerIntegrityRules.WithinContractReadBudget(new List<Transaction> { escaped }, Gate));
                }
                finally { Globals.ContractBodyKeySpellingHeight = priorSpelling; }
            }
            finally { (Globals.ContractBlockReadBudgetHeight, Globals.MaxBlockContractReadWork) = prior; }
        }

        /// <summary>
        /// The producer spends the block's read allowance as it verifies the pool: once a body does not fit what is left, the
        /// allowance counts as spent and later transactions carrying contract data stay in the pool for a later block without
        /// being verified (a plain payment is still taken). Applied only after the whole pool was verified, a pool of heavy
        /// bodies cost every producer the reading of all of them, on every block.
        /// </summary>
        [Fact]
        public async Task ThePoolPass_StopsVerifyingContractData_OnceTheBlocksReadAllowanceIsSpent()
        {
            var prior = (Globals.ContractBlockReadBudgetHeight, Globals.MaxBlockContractReadWork);
            try
            {
                TipAtGate();
                var uids = Enumerable.Range(0, 3).Select(_ => NewUid()).ToList();
                foreach (var uid in uids) Stored(uid, Evolving(uid, "first"));
                var rewrites = uids.Select((uid, i) => Call("Update()", uid, Evolving(uid, "second"), _owner, _owner.Address)).ToList();
                long each;
                using (var alone = VerifiedXCore.Trillium.ContractReadWork.Begin()) { Assert.True((await Admit(rewrites[0])).Item1); each = alone.Units; }

                Globals.ContractBlockReadBudgetHeight = Gate;
                Globals.MaxBlockContractReadWork = (each + each / 2) * 10 / 9;                 // room for one and a half
                // A plain payment from another sender, after them in the pool: it reads no contract code and is still taken.
                var payment = new Transaction { FromAddress = _stranger.Address, ToAddress = _minter.Address, Amount = 0.5M, Fee = 0M, Nonce = 0, Timestamp = TimeUtil.GetTime() + 1, TransactionType = TransactionType.TX };
                payment.Fee = FeeCalcService.CalculateTXFee(payment);
                payment.Build();
                payment.Signature = SignatureService.CreateSignature(payment.Hash, _stranger.Key, _stranger.Pub);
                var (paymentOk, paymentWhy) = await Admit(payment);
                Assert.True(paymentOk, "payment: " + paymentWhy);
                foreach (var tx in rewrites.Append(payment)) { tx.TransactionRating = TransactionRating.A; TransactionData.GetPool().InsertSafe(tx); }   // rated, as admission rates them
                var leftBefore = TransactionData.LeftForReadsForTests;
                var taken = await TransactionData.ProcessTxPool();
                Assert.True(taken.Count(t => rewrites.Any(r => r.Hash == t.Hash)) == 1, $"taken {taken.Count(t => rewrites.Any(r => r.Hash == t.Hash))} of 3; left {TransactionData.LeftForReadsForTests - leftBefore}; pooled {rewrites.Count(r => TransactionData.GetPool().FindOne(p => p.Hash == r.Hash) != null)}");   // the first fits
                Assert.Equal(2, TransactionData.LeftForReadsForTests - leftBefore);            // the second did not fit; the third is not verified
                Assert.All(rewrites, r => Assert.NotNull(TransactionData.GetPool().FindOne(p => p.Hash == r.Hash)));   // all still pooled
                Assert.Contains(taken, t => t.Hash == payment.Hash);
            }
            finally { (Globals.ContractBlockReadBudgetHeight, Globals.MaxBlockContractReadWork) = prior; }
        }

        /// <summary>
        /// What the producer leaves for a later block once the read allowance is spent: a transaction that carries a contract
        /// body, a sale completion, a rewrite or evolution of a stored body. A vote, a name registration or any other data
        /// that is no contract call reads no contract code and is still taken.
        /// </summary>
        [Fact]
        public void OnlyTransactionsThatMayReadContractCode_WaitForTheReadAllowance()
        {
            var uid = NewUid();
            Assert.True(LedgerIntegrityRules.MayReadContractCode(Call("Update()", uid, Evolving(uid, "second"), _owner, _owner.Address), Gate));
            Assert.True(LedgerIntegrityRules.MayReadContractCode(Call("Update()", uid, "", _owner, _owner.Address), Gate));     // a rewrite reads the stored body
            Assert.True(LedgerIntegrityRules.MayReadContractCode(new Transaction { TransactionType = TransactionType.NFT_SALE, Data = JsonConvert.SerializeObject(new { Function = "Sale_Complete()", ContractUID = uid }) }, Gate));
            Assert.False(LedgerIntegrityRules.MayReadContractCode(new Transaction { TransactionType = TransactionType.ADNR, Data = JsonConvert.SerializeObject(new { Function = "AdnrCreate()", Name = "somename" }) }, Gate));
            Assert.False(LedgerIntegrityRules.MayReadContractCode(new Transaction { TransactionType = TransactionType.VOTE, Data = JsonConvert.SerializeObject(new { TopicUID = "t1", VoteType = 1 }) }, Gate));
            Assert.False(LedgerIntegrityRules.MayReadContractCode(new Transaction { TransactionType = TransactionType.TX, Data = null }, Gate));
        }

        /// <summary>
        /// Admission refuses one transaction carrying more read work than a block's producer takes (nine tenths of the cap): it
        /// would never be taken into a block and was verified again on every block until it aged out. A block still holds it
        /// up to the whole cap.
        /// </summary>
        [Fact]
        public async Task Admission_RefusesOneTransactionOverTheProducersRoom_ABlockStillTakesItUpToTheCap()
        {
            var prior = (Globals.ContractBlockReadBudgetHeight, Globals.MaxBlockContractReadWork);
            try
            {
                TipAtGate();
                var uid = NewUid();
                Stored(uid, Evolving(uid, "first"));
                var rewrite = Call("Update()", uid, Evolving(uid, "second"), _owner, _owner.Address);
                long each;
                using (var alone = VerifiedXCore.Trillium.ContractReadWork.Begin()) { Assert.True((await Admit(rewrite)).Item1); each = alone.Units; }

                Globals.ContractBlockReadBudgetHeight = Gate;
                Globals.MaxBlockContractReadWork = each * 10 / 9 - 1;                          // nine tenths of it under the body; the whole cap over it
                Assert.True(each > Globals.MaxBlockContractReadWork / 10 * 9 && each <= Globals.MaxBlockContractReadWork);
                var (admitted, why) = await Admit(rewrite);
                Assert.False(admitted);
                Assert.StartsWith(LedgerIntegrityRules.CarriedReadOverBudget, why);
                Assert.True((await InBlock(rewrite, Gate)).Item1);
            }
            finally { (Globals.ContractBlockReadBudgetHeight, Globals.MaxBlockContractReadWork) = prior; }
        }

        /// <summary>
        /// A wallet or API read of contract code runs within a budget per read: a body costing more than a read may is
        /// stopped there, where it ran with no limit before. The budget comes from the request's scope
        /// (ContractReadBudgetFilter); without one the read runs as it always did.
        /// </summary>
        [Fact]
        public async Task AnApiRequestsContractRead_RunsWithinABudget()
        {
            var uid = NewUid();
            var grown = Grown(uid);
            SmartContractMain.GenerateSmartContractInMemory(grown);                       // no scope: no budget
            var filter = new VerifiedXCore.Trillium.ContractReadBudgetFilter();
            var http = new Microsoft.AspNetCore.Http.DefaultHttpContext();
            var action = new Microsoft.AspNetCore.Mvc.ActionContext(http, new Microsoft.AspNetCore.Routing.RouteData(), new Microsoft.AspNetCore.Mvc.Abstractions.ActionDescriptor());
            var executing = new Microsoft.AspNetCore.Mvc.Filters.ActionExecutingContext(action, new List<Microsoft.AspNetCore.Mvc.Filters.IFilterMetadata>(), new Dictionary<string, object?>(), new object());
            Exception? stopped = null;
            await filter.OnActionExecutionAsync(executing, () =>
            {
                try { SmartContractMain.GenerateSmartContractInMemory(grown); }
                catch (Exception ex) { stopped = ex; }
                return Task.FromResult(new Microsoft.AspNetCore.Mvc.Filters.ActionExecutedContext(action, new List<Microsoft.AspNetCore.Mvc.Filters.IFilterMetadata>(), new object()));
            });
            Assert.IsType<VerifiedXCore.Trillium.ContractReadLimitException>(stopped);
        }
    }
}
