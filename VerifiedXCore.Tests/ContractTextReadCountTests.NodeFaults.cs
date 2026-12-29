using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Models.SmartContracts;
using VerifiedXCore.Services;
using VerifiedXCore.Trillium;
using VerifiedXCore.Utilities;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;
using VBTCService = VerifiedXCore.Bitcoin.Services.VBTCService;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A fault of this node while it reads the text of a contract's code (its disk, its memory) says nothing of the code: no rule takes it
    /// for an answer. A block whose judgement needs one is neither taken nor blamed, and is judged as on every other node once the text reads.
    /// </summary>
    public partial class ContractTextReadCountTests
    {
        private static readonly Func<Exception>[] NodeFaults =
        {
            () => new OutOfMemoryException(), () => new System.IO.IOException("the disk"), () => new UnauthorizedAccessException("the disk"),
        };

        /// <summary>Runs <paramref name="act"/> while the text of each of <paramref name="bodies"/> fails to read, <paramref name="times"/> times and then no more.</summary>
        private static async Task<T> WhileTextFails<T>(Func<Exception> fault, int times, Func<Task<T>> act, params string[] bodies)
        {
            var faults = 0;
            LedgerIntegrityRules.ForgetStoredFeatureReads();
            LedgerIntegrityRules.ParseFactsForTests = body => { if (bodies.Contains(body) && faults < times) { faults++; throw fault(); } };
            try { return await act(); }
            finally
            {
                LedgerIntegrityRules.ParseFactsForTests = null;
                Assert.True(faults > 0, "nothing read the text");
            }
        }

        private static string VaultBody(string uid, V minter) => VbtcTestContracts.VaultContractData(uid, minter.Address, "bc1q" + uid[..32].PadLeft(38, '5'));

        private static string V1Body(string uid, V minter) => VbtcTestContracts.BuildContractData(uid, minter.Address, new List<SmartContractFeatures>
        {
            new()
            {
                FeatureName = FeatureName.Tokenization,
                FeatureFeatures = JObject.FromObject(new TokenizationFeature { AssetName = "Bitcoin", AssetTicker = "BTC", DepositAddress = "bc1qv1deposit", PublicKeyProofs = "[]", ImageBase = "default" }),
            },
        });

        /// <summary>The block is not taken and nobody is blamed while the fault lasts, and is then judged as on a node that never had it.</summary>
        private async Task IsJudgedOnceTheTextReads(VfxTx tx, bool valid, params string[] bodies)
        {
            var tip = Globals.LastBlock;
            foreach (var fault in NodeFaults)
            {
                var block = NextBlock(null, null, tx);
                Assert.False(await WhileTextFails(fault, int.MaxValue, () => BlockValidatorService.ValidateBlock(Relayed(block), false), bodies));
                Assert.Same(tip, Globals.LastBlock);
                Assert.False(BlockValidatorService.WasRefusedForItsContents(block.Height, block.Hash), "blamed for a fault of this node");
                await Assert.ThrowsAsync<NodeStateFaultException>(() => WhileTextFails(fault, int.MaxValue,
                    () => TransactionValidatorService.VerifyTX(tx, blockVerify: true, blockHeight: block.Height, blockTimestamp: block.Timestamp), bodies));
            }
            // One that passes while the text is read again: the answer of every other node, at once.
            var next = NextBlock(null, null, tx);
            LedgerIntegrityRules.ForgetStoredFeatureReads();
            Assert.Equal(valid, await WhileTextFails(NodeFaults[1], 2, () => BlockValidatorService.ValidateBlock(Relayed(next), false), bodies));
            Assert.Equal((valid ? next.Height : tip.Height, !valid), (Tip, BlockValidatorService.WasRefusedForItsContents(next.Height, next.Hash)));
        }

        /// <summary>A mint that carries a vault's code without its key ceremony is refused by every node: a node that could not read the code took it.</summary>
        [Fact]
        public async Task AMintOfAVaultWithoutItsKeyCeremony_IsNotTaken_WhileItsTextCannotBeRead()
        {
            await Start();
            var prior = Globals.VbtcV2DkgAttestationHeight;
            try
            {
                Globals.VbtcV2DkgAttestationHeight = 1;
                Globals.ContractTextReadCountHeight = Tip + 1;
                var uid = NewUid();
                var body = VaultBody(uid, Casters[0]);
                await IsJudgedOnceTheTextReads(Mint(uid, body, Casters[0]), valid: false, body);
                Assert.Null(SmartContractStateTrei.GetSmartContractState(uid));
            }
            finally { Globals.VbtcV2DkgAttestationHeight = prior; }
        }

        /// <summary>An ordinary mint is taken by every node, and by this one once it reads its code.</summary>
        [Fact]
        public async Task AnOrdinaryMint_IsTakenOnceItsTextReads()
        {
            await Start();
            var prior = Globals.VbtcV2DkgAttestationHeight;
            try
            {
                Globals.VbtcV2DkgAttestationHeight = 1;
                Globals.ContractTextReadCountHeight = Tip + 1;
                var uid = NewUid();
                var body = Plain(uid, Casters[0]);
                await IsJudgedOnceTheTextReads(Mint(uid, body, Casters[0]), valid: true, body);
                Assert.NotNull(SmartContractStateTrei.GetSmartContractState(uid));
            }
            finally { Globals.VbtcV2DkgAttestationHeight = prior; }
        }

        /// <summary>A transfer reads the code of the vault it names, where reads have a budget and their text does not count yet.</summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ATransferOfAVault_IsJudgedOnceItsTextReads(bool watched)
        {
            await Start();
            if (watched) Globals.BitcoinAttestationHeight = 1;
            Globals.ContractTextReadCountHeight = Tip + 5;
            var vault = Watched(Casters[0], watched);
            await IsJudgedOnceTheTextReads(TransferFrom(Casters[0], Casters[1], vault), valid: true, SmartContractStateTrei.GetSmartContractState(vault)!.ContractData!);
            Assert.Equal(0.01M, VaultLedgerStore.Balance(SmartContractStateTrei.GetSmartContractState(vault), Casters[1].Address));
        }

        /// <summary>The rules beside it that ask the same of a contract's text: V1 vBTC stays closed, and a contract that is no vault does not become one.</summary>
        [Theory]
        [InlineData("mint of V1")]
        [InlineData("burn of V1")]
        [InlineData("rewrite into a vault")]
        public async Task WhatARuleRefusesByAContractsText_IsNotTaken_WhileItCannotBeRead(string what)
        {
            await Start();
            var prior = Globals.VaultRewriteRulesHeight;
            try
            {
                Globals.VaultRewriteRulesHeight = 1;
                Globals.ContractTextReadCountHeight = Tip + 1;
                var (uid, by) = (NewUid(), Casters[0]);
                var body = what.EndsWith("V1") ? V1Body(uid, by) : VaultBody(uid, by);
                var tx = what switch
                {
                    "mint of V1" => Mint(uid, body, by),
                    "burn of V1" => Call("Burn()", TransactionType.NFT_BURN, Stored(uid, body, by), null, by, by.Address),
                    _ => Call("Update()", TransactionType.NFT_TX, Stored(uid, Plain(uid, by), by), body, by, by.Address),
                };
                await IsJudgedOnceTheTextReads(tx, valid: false, body);
            }
            finally { Globals.VaultRewriteRulesHeight = prior; }
        }

        /// <summary>The rule for a carried body unpacks and parses it by itself: a fault there is no refusal either.</summary>
        [Fact]
        public async Task ACarriedBodyThatCannotBeParsedNow_IsNotRefused()
        {
            await Start();
            Globals.ContractTextReadCountHeight = Tip + 1;
            var (uid, parse) = (NewUid(), LedgerIntegrityRules.ParseContractBody);
            var mint = Mint(uid, Plain(uid, Casters[0]), Casters[0]);
            var block = NextBlock(null, null, mint);
            foreach (var fault in NodeFaults)
            {
                LedgerIntegrityRules.ParseContractBody = _ => throw fault();
                try
                {
                    Assert.False(await BlockValidatorService.ValidateBlock(Relayed(block), false));
                    await Assert.ThrowsAsync<NodeStateFaultException>(() => TransactionValidatorService.VerifyTX(mint, blockVerify: true, blockHeight: block.Height, blockTimestamp: block.Timestamp));
                    // A producer that cannot tell what it costs leaves it for a later block.
                    Assert.Empty(LedgerIntegrityRules.WithinContractReadBudget(new List<VfxTx> { mint }, block.Height, block.Timestamp));
                }
                finally { LedgerIntegrityRules.ParseContractBody = parse; }
                Assert.False(BlockValidatorService.WasRefusedForItsContents(block.Height, block.Hash));
            }
            Assert.Single(LedgerIntegrityRules.WithinContractReadBudget(new List<VfxTx> { mint }, block.Height, block.Timestamp));
            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(block), false));

            // A parser that gives up on the text itself is an answer, as before.
            LedgerIntegrityRules.ParseContractBody = _ => throw new InvalidOperationException("the parser");
            try
            {
                var (ok, why) = await TransactionValidatorService.VerifyTX(Mint(NewUid(), Plain(NewUid(), Casters[1]), Casters[1]), blockVerify: true, blockHeight: Tip + 1, blockTimestamp: TimeUtil.GetTime());
                Assert.False(ok);
                Assert.Contains("cannot be read", why);
            }
            finally { LedgerIntegrityRules.ParseContractBody = parse; }
        }

        private static readonly string[] JudgedByTheirText =
        {
            "vault mint without its ceremony", "ordinary mint", "mint of V1", "mint naming another contract", "mint of code that reads the clock", "burn of V1",
            "rewrite into a vault", "royalty taken out", "royalty taken out of the longest code that reads the clock", "mint of the longest code that reads the clock", "transfer of a vault", "transfer of a watched vault",
        };
        public static IEnumerable<object[]> JudgedByTheirTextAtBothCounts() => JudgedByTheirText.SelectMany(what => new[] { new object[] { what, true }, new object[] { what, false } })
            .Where(row => !((bool)row[1] && (string)row[0] == "transfer of a watched vault")); // reads no code from the height

        /// <summary><paramref name="body"/> with a function that asks the clock, and blanks up to the most characters a body may have: within them, and past them with the clock a block writes in front.</summary>
        private static string LongestThatReadsTheClock(string body)
        {
            var source = NEW29_ContractCodeTests.Source(NEW29_ContractCodeTests.WithCode(body, "function Passed() : bool { return dateProc(\"5\") }"));
            return Pack(source.PadRight(LedgerIntegrityRules.MaxContractBodyChars - 20));
        }

        /// <summary>A transaction of the kind <paramref name="what"/> about a contract no node has read yet, and the code that decides it.</summary>
        private (VfxTx Tx, string Code) JudgedByItsText(string what)
        {
            var (uid, by) = (NewUid(), Casters[0]);
            string Royal() => VbtcTestContracts.BuildContractData(uid, by.Address, new List<SmartContractFeatures>
            {
                new() { FeatureName = FeatureName.Royalty, FeatureFeatures = JObject.FromObject(new RoyaltyFeature { RoyaltyType = RoyaltyType.Percent, RoyaltyAmount = 0.05M, RoyaltyPayToAddress = by.Address }) },
            });
            VfxTx Burn(string code) => Call("Burn()", TransactionType.NFT_BURN, Stored(uid, code, by), null, by, by.Address);
            VfxTx Update(string from, string to) => Call("Update()", TransactionType.NFT_TX, Stored(uid, from, by), to, by, by.Address);
            string code;
            switch (what)
            {
                case "vault mint without its ceremony": return (Mint(uid, code = VaultBody(uid, by), by), code);
                case "ordinary mint": return (Mint(uid, code = Plain(uid, by), by), code);
                case "mint of V1": return (Mint(uid, code = V1Body(uid, by), by), code);
                case "mint naming another contract": return (Mint(uid, code = Pack($"let SmartContractUID = \"{NewUid()}\"\nlet broken = = (\n"), by), code);
                case "burn of V1": return (Burn(code = V1Body(uid, by)), code);
                case "mint of code that reads the clock": return (Mint(uid, code = NEW29_ContractCodeTests.WithCode(Plain(uid, by), "var passed = dateProc(\"5\")"), by), code);
                case "rewrite into a vault": return (Update(Plain(uid, by), code = VaultBody(uid, by)), code);
                case "royalty taken out": return (Update(code = Royal(), Plain(uid, by)), code);
                case "royalty taken out of the longest code that reads the clock": return (Update(code = LongestThatReadsTheClock(Royal()), Plain(uid, by)), code);
                case "mint of the longest code that reads the clock": return (Mint(uid, code = LongestThatReadsTheClock(Royal()), by), code);
                default:
                    var vault = Watched(by, what.Contains("watched"));
                    return (TransferFrom(by, Casters[1], vault), SmartContractStateTrei.GetSmartContractState(vault)!.ContractData!);
            }
        }

        /// <summary>
        /// The text of a contract's code is read several times in one judgement: for what it is, for what it costs, and each time the code runs.
        /// Whichever of those reads meets a fault of this node, no rule answers for it: the transaction is judged, and counted, as on every other
        /// node, or it is not judged. With one that lasts it is not judged.
        /// </summary>
        [Theory]
        [MemberData(nameof(JudgedByTheirTextAtBothCounts))]
        public async Task WhicheverReadOfTheTextFails_NoRuleAnswersForIt(string what, bool textCounts)
        {
            await Start();
            var prior = (Globals.VbtcV2DkgAttestationHeight, Globals.VaultRewriteRulesHeight);
            var parse = LedgerIntegrityRules.ParseContractBody;
            try
            {
                (Globals.VbtcV2DkgAttestationHeight, Globals.VaultRewriteRulesHeight) = (1, 1);
                if (what.Contains("watched")) Globals.BitcoinAttestationHeight = 1;
                Globals.ContractTextReadCountHeight = textCounts ? Tip + 1 : Tip + 5;
                var now = TimeUtil.GetTime();

                // The reads of the code's text, and what the judgement says when those from <first> to <last> fail.
                async Task<(string Said, long Units, int Reads, int Failed)> Judged(int first, int last)
                {
                    var (tx, code) = JudgedByItsText(what);
                    var text = NEW29_ContractCodeTests.Source(code);
                    var (reads, failed) = (0, 0);
                    void Reading(string of)
                    {
                        if (of != code && !of.EndsWith(text, StringComparison.Ordinal)) return; // (a block writes its clock in front)
                        if (++reads < first || reads > last) return;
                        failed++;
                        throw failed % 2 == 1 ? new OutOfMemoryException() : new System.IO.IOException("the disk");
                    }
                    LedgerIntegrityRules.ForgetStoredFeatureReads();
                    LedgerIntegrityRules.ReadTextForTests = LedgerIntegrityRules.ParseFactsForTests = Reading;
                    LedgerIntegrityRules.ParseContractBody = of => { Reading(of); return parse(of); };
                    using var block = ContractReadWork.BeginBlock();
                    try
                    {
                        var (ok, why) = await TransactionValidatorService.VerifyTX(tx, blockVerify: true, blockHeight: Tip + 1, blockTimestamp: now);
                        return ($"{ok} {System.Text.RegularExpressions.Regex.Replace(why, "[0-9a-f]{32}:[0-9]+", "uid")}", block.Units, reads, failed);
                    }
                    catch (NodeStateFaultException) { return ("no verdict", 0, reads, failed); }
                    finally { LedgerIntegrityRules.ReadTextForTests = LedgerIntegrityRules.ParseFactsForTests = null; LedgerIntegrityRules.ParseContractBody = parse; }
                }

                var clean = await Judged(int.MaxValue, 0);
                Assert.StartsWith(what.StartsWith("ordinary") || what.StartsWith("transfer") || (what.StartsWith("mint") && what.EndsWith("clock")) ? "True" : "False", clean.Said);
                Assert.True(clean.Reads >= 2, $"{clean.Reads}");
                var judged = 0;
                for (var at = 1; at <= clean.Reads; at++)
                {
                    var lasting = await Judged(at, int.MaxValue);
                    Assert.True(lasting.Failed > 0);
                    Assert.True(lasting.Said == "no verdict", $"from read {at} of {clean.Reads} on: {lasting.Said}");
                    var passing = await Judged(at, at);
                    Assert.Equal(1, passing.Failed);
                    if (passing.Said == "no verdict") continue;                                                         // judged again
                    judged++;
                    Assert.True((passing.Said, passing.Units) == (clean.Said, clean.Units), $"at read {at} of {clean.Reads}: {passing.Said}, {passing.Units} units, not {clean.Said}, {clean.Units}");
                }
                Assert.True(judged > 0);
            }
            finally { (Globals.VbtcV2DkgAttestationHeight, Globals.VaultRewriteRulesHeight) = prior; }
        }

        /// <summary>The same for a whole block where only the runs of the code fail to read it, once its text was found to be a vault's.</summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AMintOfAVaultWithoutItsKeyCeremony_IsNotTaken_WhileItsRunsCannotReadIt(bool textCounts)
        {
            await Start();
            var prior = Globals.VbtcV2DkgAttestationHeight;
            try
            {
                Globals.VbtcV2DkgAttestationHeight = 1;
                Globals.ContractTextReadCountHeight = textCounts ? Tip + 1 : Tip + 5;
                var (tip, uid) = (Tip, NewUid());
                var body = VaultBody(uid, Casters[0]);
                var mint = Mint(uid, body, Casters[0]);
                foreach (var fault in NodeFaults)
                {
                    var block = NextBlock(null, null, mint);
                    LedgerIntegrityRules.ReadTextForTests = code => { if (code == body) throw fault(); };
                    try
                    {
                        Assert.False(await BlockValidatorService.ValidateBlock(Relayed(block), false));
                        // Nor does a producer take a sum for it that lacks the run.
                        Assert.Empty(LedgerIntegrityRules.WithinContractReadBudget(new List<VfxTx> { mint }, block.Height, block.Timestamp));
                    }
                    finally { LedgerIntegrityRules.ReadTextForTests = null; }
                    Assert.Equal((tip, false), (Tip, BlockValidatorService.WasRefusedForItsContents(block.Height, block.Hash)));
                }
                var judged = NextBlock(null, null, mint);
                Assert.False(await BlockValidatorService.ValidateBlock(Relayed(judged), false));
                Assert.True(BlockValidatorService.WasRefusedForItsContents(judged.Height, judged.Hash));
            }
            finally { Globals.VbtcV2DkgAttestationHeight = prior; }
        }

        /// <summary>
        /// A lack of memory while code is read is this node's only for code a body may be: not for a text that is no packed code, or is longer
        /// packed than a body is unpacked, which is told without decoding it.
        /// </summary>
        [Fact]
        public void ALackOfMemory_IsThisNodesOnlyForPackedCodeABodyMayBe()
        {
            var lack = new OutOfMemoryException();
            Assert.True(LedgerIntegrityRules.TextFaultIsThisNodes(lack, Pack("let a = 1")));
            Assert.False(LedgerIntegrityRules.TextFaultIsThisNodes(lack, "no packed code!"));
            var longer = new string('A', 4 * (2 * LedgerIntegrityRules.MaxContractBodyChars / 3 + 2));
            var before = GC.GetAllocatedBytesForCurrentThread();
            Assert.False(LedgerIntegrityRules.TextFaultIsThisNodes(lack, longer));
            Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, LedgerIntegrityRules.MaxContractBodyChars);
            Assert.True(LedgerIntegrityRules.TextFaultIsThisNodes(new System.IO.IOException("the disk"), longer));             // the disk's fault is no text's
        }

        /// <summary>
        /// Below the limits of a body a block can carry a text no node need have the memory for. A node that has not is not stopped at that block
        /// for good: it answers as it always did, and keeps nothing of it.
        /// </summary>
        [Theory]
        [InlineData("characters")]
        [InlineData("tokens")]
        public async Task ATextPastTheLimitsOfABody_DoesNotStopANodeWithoutTheMemoryForIt(string past)
        {
            await Start();
            var prior = Globals.VbtcV2DkgAttestationHeight;
            try
            {
                Globals.VbtcV2DkgAttestationHeight = 1;
                Globals.ContractTextReadCountHeight = Globals.ContractBodyKeySpellingHeight = Globals.ContractBodyLimitsHeight = Globals.ContractReadLimitsHeight = Globals.ContractRunLimitsHeight = long.MaxValue;
                Globals.StoredReadBudgetHeight = Globals.StoredBodyReadCountHeight = Globals.StoredReadOncePerBlockHeight = Globals.ContractBlockReadBudgetHeight = long.MaxValue;
                VfxTx Hidden(string uid, string body)
                {
                    var mint = Mint(uid, body, Casters[0]);
                    mint.Data = mint.Data!.Replace("\"Data\"", "\"D\\u0061ta\"");                                     // a key the size rules do not see there
                    return Signed(mint, Casters[0]);
                }
                var (large, small) = (Pack(past == "tokens" ? string.Concat(Enumerable.Repeat("1 ", LedgerIntegrityRules.MaxContractBodyTokens + 1)) : new string('\n', LedgerIntegrityRules.MaxContractBodyChars + 1)),
                    Pack(past == "tokens" ? string.Concat(Enumerable.Repeat("1 ", 1_000)) : new string('\n', 1_000)));
                foreach (var (body, taken) in new[] { (small, false), (large, true) })
                {
                    var (tip, uid) = (Tip, NewUid());
                    var block = NextBlock(null, null, Hidden(uid, body));
                    LedgerIntegrityRules.ReadTextForTests = LedgerIntegrityRules.ParseFactsForTests = code => { if (code == body) throw new OutOfMemoryException(); };
                    try
                    {
                        Assert.Equal(taken, await BlockValidatorService.ValidateBlock(Relayed(block), false));
                        Assert.Equal(taken ? tip + 1 : tip, Tip);
                    }
                    finally { LedgerIntegrityRules.ReadTextForTests = LedgerIntegrityRules.ParseFactsForTests = null; }
                    var parses = LedgerIntegrityRules.TimelessParses;
                    LedgerIntegrityRules.ContractCodeIsTimeless(body);
                    Assert.Equal(parses + 1, LedgerIntegrityRules.TimelessParses);                                      // not what was made of the fault
                }
            }
            finally { Globals.VbtcV2DkgAttestationHeight = prior; }
        }

        /// <summary>
        /// The clock a block writes in front of code can make a text longer than a body may be. A node without the memory to parse that takes no
        /// block for it that the others refuse, and refuses none they take.
        /// </summary>
        [Fact]
        public async Task TheLongestCodeThatReadsTheClock_IsJudgedAsOnEveryNode_OrNotAtAll()
        {
            await Start();
            Globals.ContractTextReadCountHeight = Tip + 1;
            foreach (var (what, valid) in new[] { ("royalty taken out of the longest code that reads the clock", false), ("mint of the longest code that reads the clock", true) })
            {
                var (tx, code) = JudgedByItsText(what);
                var text = NEW29_ContractCodeTests.Source(code);
                var (tip, faults, block) = (Tip, 0, NextBlock(null, null, tx));
                LedgerIntegrityRules.ReadTextForTests = of => { if (of.Length > LedgerIntegrityRules.MaxContractBodyChars && of.EndsWith(text, StringComparison.Ordinal)) { faults++; throw new OutOfMemoryException(); } };
                try { Assert.False(await BlockValidatorService.ValidateBlock(Relayed(block), false)); }
                finally { LedgerIntegrityRules.ReadTextForTests = null; }
                Assert.True(faults >= 3, $"{faults}");
                Assert.Equal((tip, false), (Tip, BlockValidatorService.WasRefusedForItsContents(block.Height, block.Hash)));
                Assert.Equal(valid, await BlockValidatorService.ValidateBlock(Relayed(block), false));
                Assert.Equal((valid ? tip + 1 : tip, !valid), (Tip, BlockValidatorService.WasRefusedForItsContents(block.Height, block.Hash)));
                if (valid) Assert.True(SmartContractStateTrei.GetSmartContractState(JArray.Parse(tx.Data!)[0]["ContractUID"]!.ToString())!.MinterManaged);
            }
        }

        /// <summary>Code past the limits of a body does not stop a node either that lacks the memory only for a line run after it.</summary>
        [Fact]
        public async Task ALineRunAfterCodePastTheLimitsOfABody_DoesNotStopANodeWithoutTheMemoryForIt()
        {
            await Start();
            var prior = Globals.VbtcV2DkgAttestationHeight;
            try
            {
                Globals.VbtcV2DkgAttestationHeight = 1;
                Globals.ContractTextReadCountHeight = Globals.ContractBodyKeySpellingHeight = Globals.ContractBodyLimitsHeight = Globals.ContractReadLimitsHeight = Globals.ContractRunLimitsHeight = long.MaxValue;
                Globals.StoredReadBudgetHeight = Globals.StoredBodyReadCountHeight = Globals.StoredReadOncePerBlockHeight = Globals.ContractBlockReadBudgetHeight = long.MaxValue;
                foreach (var (lines, taken) in new[] { (0, false), (LedgerIntegrityRules.MaxContractBodyChars, true) })
                {
                    var (uid, tip, faults) = (NewUid(), Tip, 0);
                    var block = NextBlock(null, null, Mint(uid, Padded(Plain(uid, Casters[0]), lines), Casters[0]));
                    LedgerIntegrityRules.ReadTextForTests = of => { if (of == "GetNFTId()") { faults++; throw new OutOfMemoryException(); } };
                    try { Assert.Equal(taken, await BlockValidatorService.ValidateBlock(Relayed(block), false)); }
                    finally { LedgerIntegrityRules.ReadTextForTests = null; }
                    Assert.True(faults > 0);
                    Assert.Equal((taken ? tip + 1 : tip, false), (Tip, BlockValidatorService.WasRefusedForItsContents(block.Height, block.Hash)));
                }
            }
            finally { Globals.VbtcV2DkgAttestationHeight = prior; }
        }

        /// <summary>
        /// A sale runs the code of the contract sold. For code within the limits of a body a node without the memory gives no verdict. For longer
        /// code, which may take more than any node has, it refuses the block: one that no node judged would come again and again from the same
        /// producer, where most nodes lack the memory. A node that lacked it for a moment takes the block when it is offered again.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ASaleOfCodePastTheLimitsOfABody_StopsNoChain_WhereNodesLackTheMemoryForIt(bool pastTheLimits)
        {
            await Start();
            Globals.ContractTextReadCountHeight = Globals.ContractBodyKeySpellingHeight = Globals.ContractBodyLimitsHeight = Globals.ContractReadLimitsHeight = Globals.ContractRunLimitsHeight = long.MaxValue;
            Globals.StoredReadBudgetHeight = Globals.StoredBodyReadCountHeight = Globals.StoredReadOncePerBlockHeight = Globals.ContractBlockReadBudgetHeight = long.MaxValue;
            var (uid, seller, buyer) = (NewUid(), Casters[0], Casters[1]);
            var code = Padded(Plain(uid, seller), pastTheLimits ? LedgerIntegrityRules.MaxContractBodyChars : 0);
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
            {
                SmartContractUID = uid, ContractData = code, MinterAddress = seller.Address, OwnerAddress = seller.Address, IsLocked = true, NextOwner = buyer.Address, PurchaseAmount = 5M, SaleKey = "k1",
            });
            var payment = Signed(new VfxTx
            {
                ToAddress = seller.Address, Amount = 5M, TransactionType = TransactionType.NFT_SALE, Data = Newtonsoft.Json.JsonConvert.SerializeObject(new { Function = "M_Sale_Complete()", ContractUID = uid }),
            }, buyer);
            var sale = Signed(new VfxTx
            {
                ToAddress = seller.Address, TransactionType = TransactionType.NFT_SALE,
                Data = Newtonsoft.Json.JsonConvert.SerializeObject(new { Function = "M_Sale_Complete()", ContractUID = uid, Royalty = false, RoyaltyAmount = 0M, RoyaltyPayTo = "", Transactions = new List<VfxTx> { payment }, KeySign = "k1" }),
            }, buyer);
            var (tip, block, faults) = (Tip, NextBlock(null, null, sale), 0);
            LedgerIntegrityRules.ReadTextForTests = of => { if (of == code) { faults++; throw new OutOfMemoryException(); } };
            try { Assert.False(await BlockValidatorService.ValidateBlock(Relayed(block), false)); }
            finally { LedgerIntegrityRules.ReadTextForTests = null; }
            Assert.True(faults > 0);
            Assert.Equal((tip, pastTheLimits), (Tip, BlockValidatorService.WasRefusedForItsContents(block.Height, block.Hash)));
            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(block), false));
            Assert.Equal(tip + 1, Tip);
        }

        /// <summary>What a read of code counts is what it read: the text is not read once more for it, where a fault would have it cost another sum than on every other node.</summary>
        [Fact]
        public async Task WhatAReadCounts_DoesNotDependOnReadingTheTextAgain()
        {
            await Start();
            var (height, now) = (Tip + 1, TimeUtil.GetTime());
            Globals.ContractTextReadCountHeight = height;
            var burns = Enumerable.Range(0, 2).Select(_ => { var uid = NewUid(); return Call("Burn()", TransactionType.NFT_BURN, Stored(uid, Plain(uid, Casters[0]), Casters[0]), null, Casters[0], Casters[0].Address); }).ToArray();
            var body = SmartContractStateTrei.GetSmartContractState(burns[0].Data!.Split('"').First(s => s.Contains(':') && s.Length > 32))!.ContractData!;
            var expected = ReadAlone(body, height, now);

            LedgerIntegrityRules.ForgetStoredFeatureReads();
            SmartContractMain.DecompileForTests = text =>
            {
                if (text != body) return;
                LedgerIntegrityRules.ForgetStoredFeatureReads();
                LedgerIntegrityRules.ParseFactsForTests = read => { if (read == body) throw new OutOfMemoryException(); };
            };
            try { Assert.Equal(expected, ReadAlone(body, height, now)); }
            finally { SmartContractMain.DecompileForTests = null; LedgerIntegrityRules.ParseFactsForTests = null; }
        }

        /// <summary>What the wallet and its API ask for themselves is answered as before, and nothing is kept of a fault.</summary>
        [Fact]
        public async Task WhatThisNodeReadsForItself_IsAnsweredDuringAFault_AndNotKept()
        {
            await Start();
            var uid = Watched(Casters[0], watched: false);
            var row = SmartContractStateTrei.GetSmartContractState(uid)!;
            var (vault, v1, timeless) = await WhileTextFails(NodeFaults[1], int.MaxValue,
                () => Task.FromResult((VBTCService.IsVbtcV2Contract(row), VBTCService.IsVbtcV1Contract(row), LedgerIntegrityRules.ContractCodeIsTimeless(row.ContractData))), row.ContractData!);
            Assert.Equal((false, false, false), (vault, v1, timeless));
            Assert.Equal((true, false, true), (VBTCService.IsVbtcV2Contract(row), VBTCService.IsVbtcV1Contract(row), LedgerIntegrityRules.ContractCodeIsTimeless(row.ContractData)));
        }

        /// <summary>
        /// Nor is what leaves a vault, whichever read of it fails and whatever catch answers for that: a transfer the node remembers, one with too
        /// much text for that, which the block's own check reads again, and a withdrawal request.
        /// </summary>
        [Theory]
        [InlineData("ReadVbtcV2TransferOutflows", 0)]
        [InlineData("ReadVbtcV2TransferOutflows", VBTCService.MaxRememberedOutflowData)]
        [InlineData("GetVbtcV2WithdrawalOutflows", 0)]
        public async Task WhatLeavesAVaultAndCannotBeReadNow_IsNoVerdictOnItsBlock(string reader, int pad)
        {
            await Start();
            var prior = Globals.SameBlockReadsHeight;
            (Globals.BitcoinAttestationHeight, Globals.SameBlockReadsHeight) = (1, Tip + 1);
            try
            {
                var (vault, by) = (Watched(Casters[0]), Casters[0]);
                var tx = reader == "ReadVbtcV2TransferOutflows" ? TransferFrom(by, Casters[1], vault) : new VfxTx
                {
                    ToAddress = by.Address, TransactionType = TransactionType.VBTC_V2_WITHDRAWAL_REQUEST,
                    Data = new JObject { ["Function"] = "VBTCWithdrawalRequest()", ["ContractUID"] = vault, ["BTCAddress"] = "bc1qw508d6qejxtdg4y5r3zarvary0c5xw7kv8f3t4", ["Amount"] = 0.01M, ["FeeRate"] = 10 }.ToString(),
                };
                tx.Data += new string(' ', pad);
                var (block, tip, failures) = (NextBlock(null, null, Signed(tx, by)), Tip, 0);
                for (bool failed = true, taken = false; failed; failures += failed ? 1 : 0)
                {
                    failed = await RawSendWaitingOverspendTests.OutOfMemoryIn(reader, async () => taken = await BlockValidatorService.ValidateBlock(Relayed(block), false), only: failures + 1) > 0;
                    Assert.Equal((!failed, failed ? tip : tip + 1, false), (taken, Tip, BlockValidatorService.WasRefusedForItsContents(block.Height, block.Hash)));
                }
                Assert.InRange(failures, pad > 0 ? 6 : 3, 40);
            }
            finally { Globals.SameBlockReadsHeight = prior; }
        }
    }
}
