using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Models.SmartContracts;
using VerifiedXCore.Services;
using VerifiedXCore.Trillium;
using VerifiedXCore.Utilities;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A fault of this node while it runs a contract's code (its memory, its disk) says no more of the code than one while it reads the text:
    /// what is judged by it is judged as on every other node, or not at all.
    /// </summary>
    public partial class ContractTextReadCountTests
    {
        /// <summary>What a run meets. The language's own functions catch what fails in their arguments, a lack of memory too, and the code runs on.</summary>
        private static readonly string[] RunFaults = { "memory", "memory, caught by the code", "disk" };

        private static void Meet(string fault)
        {
            if (fault == "disk") throw new System.IO.IOException("the disk");
            if (fault == "memory") throw new OutOfMemoryException();
            try { throw new OutOfMemoryException(); }
            catch (OutOfMemoryException) { }
        }

        /// <summary>Runs <paramref name="act"/> while every run from <paramref name="first"/> to <paramref name="last"/> meets <paramref name="fault"/>.</summary>
        private static async Task<(T Result, int Runs, int Met)> WhileRunsMeet<T>(string fault, int first, int last, Func<Task<T>> act)
        {
            var (runs, met) = (0, 0);
            LedgerIntegrityRules.ForgetStoredFeatureReads();
            TrilliumRepl.RunForTests = _ =>
            {
                if (++runs < first || runs > last) return;
                met++;
                Meet(fault);
            };
            try { return (await act(), runs, met); }
            finally { TrilliumRepl.RunForTests = null; }
        }

        private static readonly string[] JudgedByRuns =
        {
            "vault mint without its ceremony", "ordinary mint", "mint of V1", "burn of V1", "rewrite into a vault", "royalty taken out", "transfer of a vault",
            "transfer of a watched vault",
        };
        public static IEnumerable<object[]> JudgedByRunsWithEachFault() => JudgedByRuns.SelectMany(what => RunFaults.Select(fault => new object[] { what, fault }));

        private static bool IsGood(string what) => what.StartsWith("ordinary") || what.StartsWith("transfer");

        [Theory]
        [MemberData(nameof(JudgedByRunsWithEachFault))]
        public async Task WhicheverRunOfTheCodeFails_NoRuleAnswersForIt(string what, string fault)
        {
            await Start();
            var prior = (Globals.VbtcV2DkgAttestationHeight, Globals.VaultRewriteRulesHeight);
            try
            {
                (Globals.VbtcV2DkgAttestationHeight, Globals.VaultRewriteRulesHeight) = (1, 1);
                if (what.Contains("watched")) Globals.BitcoinAttestationHeight = 1;
                Globals.ContractTextReadCountHeight = what.Contains("watched") ? Tip + 5 : Tip + 1;                      // (from it such a transfer runs no code)
                var now = TimeUtil.GetTime();
                async Task<(string Said, long Units, int Runs, int Met)> Judged(int first, int last)
                {
                    var (tx, _) = JudgedByItsText(what);
                    var ((said, units), runs, met) = await WhileRunsMeet(fault, first, last, async () =>
                    {
                        using var block = ContractReadWork.BeginBlock();
                        try
                        {
                            var (ok, why) = await TransactionValidatorService.VerifyTX(tx, blockVerify: true, blockHeight: Tip + 1, blockTimestamp: now);
                            return ($"{ok} {System.Text.RegularExpressions.Regex.Replace(why, "[0-9a-f]{32}:[0-9]+", "uid")}", block.Units);
                        }
                        catch (NodeStateFaultException) { return ("no verdict", 0L); }
                    });
                    return (said, units, runs, met);
                }

                var clean = await Judged(int.MaxValue, 0);
                Assert.StartsWith(IsGood(what) ? "True" : "False", clean.Said);
                Assert.True(clean.Runs >= 1, $"{clean.Runs} runs");
                foreach (var at in new[] { 1, 2, 3, clean.Runs / 2, clean.Runs - 1, clean.Runs }.Where(at => at >= 1 && at <= clean.Runs).Distinct())
                {
                    var lasting = await Judged(at, int.MaxValue);
                    Assert.True(lasting.Met > 0);
                    Assert.True(lasting.Said == "no verdict", $"from run {at} of {clean.Runs} on: {lasting.Said}");
                    var passing = await Judged(at, at);
                    Assert.Equal(1, passing.Met);
                    // A carried body is read once in a judgement: the block is judged again. A stored one is read again at once.
                    if (passing.Said == "no verdict" && !what.StartsWith("transfer") && what != "burn of V1") continue;
                    Assert.True((passing.Said, passing.Units) == (clean.Said, clean.Units), $"at run {at} of {clean.Runs}: {passing.Said}, {passing.Units} units, not {clean.Said}, {clean.Units}");
                }
            }
            finally { (Globals.VbtcV2DkgAttestationHeight, Globals.VaultRewriteRulesHeight) = prior; }
        }

        /// <summary>The whole block: neither taken nor blamed while the fault lasts, or when one passes, and judged as on every other node when it is over.</summary>
        [Theory]
        [InlineData("vault mint without its ceremony")]
        [InlineData("ordinary mint")]
        [InlineData("mint of V1")]
        [InlineData("rewrite into a vault")]
        [InlineData("royalty taken out")]
        [InlineData("transfer of a vault")]
        public async Task ABlockWhoseCodeCannotBeRunNow_IsNeitherTakenNorBlamed(string what)
        {
            await Start();
            var prior = (Globals.VbtcV2DkgAttestationHeight, Globals.VaultRewriteRulesHeight);
            try
            {
                (Globals.VbtcV2DkgAttestationHeight, Globals.VaultRewriteRulesHeight) = (1, 1);
                Globals.ContractTextReadCountHeight = Tip + 1;
                var valid = IsGood(what);
                foreach (var fault in RunFaults)
                {
                    var (tip, block) = (Tip, NextBlock(null, null, JudgedByItsText(what).Tx));
                    var (taken, _, met) = await WhileRunsMeet(fault, 1, int.MaxValue, () => BlockValidatorService.ValidateBlock(Relayed(block), false));
                    Assert.True(met > 0);
                    Assert.Equal((false, tip, false), (taken, Tip, BlockValidatorService.WasRefusedForItsContents(block.Height, block.Hash)));
                    (taken, _, met) = await WhileRunsMeet(fault, 1, 1, () => BlockValidatorService.ValidateBlock(Relayed(block), false));
                    Assert.Equal(1, met);
                    if (!taken && !BlockValidatorService.WasRefusedForItsContents(block.Height, block.Hash))
                    {
                        Assert.NotEqual("transfer of a vault", what);                                                    // stored code is read again at once
                        taken = await BlockValidatorService.ValidateBlock(Relayed(block), false);
                    }
                    Assert.Equal((valid, valid ? tip + 1 : tip, !valid), (taken, Tip, BlockValidatorService.WasRefusedForItsContents(block.Height, block.Hash)));
                    Assert.True(StateTreiStatusService.GetStatus() is not { IsSynced: false });
                }
            }
            finally { (Globals.VbtcV2DkgAttestationHeight, Globals.VaultRewriteRulesHeight) = prior; }
        }

        /// <summary>
        /// Where nothing bounds the memory code takes (no limit on a run yet, or a read of more runs than a judged one may make), code can be written
        /// that no node has the memory for. A lack of memory there stops no node at the block: it is answered as before. A fault of the disk is no
        /// answer at any height.
        /// </summary>
        [Fact]
        public async Task ALackOfMemory_WhereNothingBoundsWhatCodeTakes_StopsNoNodeAtTheBlock()
        {
            await Start();
            var prior = Globals.VbtcV2DkgAttestationHeight;
            try
            {
                Globals.VbtcV2DkgAttestationHeight = 1;
                Globals.ContractTextReadCountHeight = Globals.ContractBodyKeySpellingHeight = Globals.ContractBodyLimitsHeight = Globals.ContractReadLimitsHeight = long.MaxValue;
                Globals.StoredReadBudgetHeight = Globals.StoredBodyReadCountHeight = Globals.StoredReadOncePerBlockHeight = Globals.ContractBlockReadBudgetHeight = long.MaxValue;
                async Task<string> Judged(VfxTx tx, string fault, int from)                                               // from that run of each read on
                {
                    var (run, met) = (0, 0);
                    TrilliumRepl.RunForTests = text =>
                    {
                        run = text.Contains("SmartContractUID =") ? 1 : run + 1;
                        if (run < from) return;
                        met++;
                        Meet(fault);
                    };
                    try { return (await TransactionValidatorService.VerifyTX(tx, blockVerify: true, blockHeight: Tip + 1, blockTimestamp: TimeUtil.GetTime())).Item1 ? "taken" : "refused"; }
                    catch (NodeStateFaultException) { return "no verdict"; }
                    finally
                    {
                        TrilliumRepl.RunForTests = null;
                        Assert.True(met > 0, "no run met it");
                    }
                }

                VfxTx Vault() { var uid = NewUid(); return Mint(uid, VaultBody(uid, Casters[0]), Casters[0]); }
                Assert.Equal("no verdict", await Judged(Vault(), "memory", 1));                                           // a run has its limits
                Globals.ContractRunLimitsHeight = Tip + 2;
                Assert.Equal("taken", await Judged(Vault(), "memory", 1));                                                // as before
                Assert.Equal("no verdict", await Judged(Vault(), "disk", 1));

                Globals.ContractRunLimitsHeight = 1;
                VfxTx Many() { var uid = NewUid(); return Mint(uid, Returning(uid, Casters[0], Times(ContractReadBudget.MaxRuns, FeatureName.Royalty), 10), Casters[0]); }
                Assert.Equal("no verdict", await Judged(Many(), "memory", 10));
                Assert.Equal("taken", await Judged(Many(), "memory", ContractReadBudget.MaxRuns + 1));
                Assert.Equal("no verdict", await Judged(Many(), "disk", ContractReadBudget.MaxRuns + 1));
            }
            finally { Globals.VbtcV2DkgAttestationHeight = prior; }
        }

        /// <summary>
        /// A producer sums what a transaction reads of stored code. With a fault in that read it has no sum: the transaction waits for a later block.
        /// One that passes changes nothing of the sum.
        /// </summary>
        [Theory]
        [InlineData("memory")]
        [InlineData("memory, caught by the code")]
        [InlineData("disk")]
        [InlineData("the text")]
        public async Task AProducersSum_OfStoredCodeItCannotRunNow_IsNone(string fault)
        {
            await Start();
            var (height, now, by) = (Tip + 1, TimeUtil.GetTime(), Casters[0]);
            Globals.ContractTextReadCountHeight = height;
            var (uid, faults) = (NewUid(), 0);
            var stored = VbtcTestContracts.BuildContractData(uid, by.Address, new List<SmartContractFeatures>
            {
                new() { FeatureName = FeatureName.Royalty, FeatureFeatures = Newtonsoft.Json.Linq.JObject.FromObject(new RoyaltyFeature { RoyaltyType = RoyaltyType.Percent, RoyaltyAmount = 0.05M, RoyaltyPayToAddress = by.Address }) },
            });
            var update = Call("Update()", TransactionType.NFT_TX, Stored(uid, stored, by), NEW29_ContractCodeTests.WithCode(stored, "let more = 1"), by, by.Address);
            async Task<(long Sum, int Kept)> Summed(int first, int last)
            {
                if (fault == "the text") LedgerIntegrityRules.ReadTextForTests = of => { if (of == stored && ++faults >= first && faults <= last) throw new OutOfMemoryException(); };
                faults = 0;
                try
                {
                    var (sum, _, _) = await WhileRunsMeet(fault, fault == "the text" ? int.MaxValue : first, last, () => Task.FromResult(LedgerIntegrityRules.StoredReadUnitsAsJudged(update, height)));
                    faults = 0;
                    var (kept, _, _) = await WhileRunsMeet(fault, fault == "the text" ? int.MaxValue : first, last, () => Task.FromResult(LedgerIntegrityRules.WithinContractReadBudget(new List<VfxTx> { update }, height, now).Count));
                    return (sum, kept);
                }
                finally { LedgerIntegrityRules.ReadTextForTests = null; }
            }
            var clean = await Summed(int.MaxValue, 0);
            Assert.InRange(clean.Sum, 1, long.MaxValue - 1);
            Assert.Equal(1, clean.Kept);
            Assert.Equal((long.MaxValue, 0), await Summed(1, int.MaxValue));
            Assert.Equal(clean.Sum, (await Summed(1, 1)).Sum);
        }

        /// <summary>What this node asks for itself (its wallet, its API) is answered during such a fault as before: not now, or no, and nothing is kept of it.</summary>
        [Fact]
        public async Task WhatThisNodeRunsForItself_IsAnsweredDuringAFault_AndNotKept()
        {
            await Start();
            var row = SmartContractStateTrei.GetSmartContractState(Watched(Casters[0], watched: false))!;
            var (during, _, met) = await WhileRunsMeet("memory", 1, int.MaxValue, () => Task.FromResult(VerifiedXCore.Bitcoin.Services.VBTCService.IsVbtcV2Contract(row)));
            Assert.True(met > 0);
            Assert.Equal((false, true), (during, VerifiedXCore.Bitcoin.Services.VBTCService.IsVbtcV2Contract(row)));
        }

        /// <summary>
        /// Code that hands a built-in something to do, goes on without it where the built-in caught a lack of memory, and then fails for what it was
        /// not given. That failure is not the code's: on a node with the memory the same code runs to its end.
        /// </summary>
        private static string FailingWithoutWhatItAskedFor(string body)
        {
            var source = NEW29_ContractCodeTests.Source(body);
            var features = System.Text.RegularExpressions.Regex.Match(source, "function GetNFTFeatures\\(\\) : string\\s*\\{[^}]*\\}").Value;
            Assert.NotEqual("", features);
            return Pack(source.Replace(features, "var Given = \"\"\nfunction Marked() : string\n{\n print(\"mark\")\n Given = \"set\"\n return \"T\"\n}\n"
                + "function GetNFTFeatures() : string\n{\n var x = getTokenDetails(Marked(), \"T\", 2, 1, false, false, \"0\", \"0\")\n var y = 10\n var z = 0\n"
                + " if Given == \"\"\n {\n  y = y / z\n }\n return Features\n}"));
        }

        /// <summary>Where the code prints its mark, inside the built-in's argument, this node has no memory.</summary>
        private sealed class NoMemoryAtTheMark : System.IO.StringWriter
        {
            public int Met;
            public override void WriteLine(string? value)
            {
                if (value != "mark") return;
                Met++;
                throw new OutOfMemoryException();
            }
        }

        [Theory]
        [InlineData("a plain contract", true)]
        [InlineData("a token", true)]
        [InlineData("a vault without its ceremony", false)]
        [InlineData("a V1 contract", false)]
        public async Task CodeThatFailsForALackOfMemoryItCaught_IsNoFailureOfTheCode(string what, bool valid)
        {
            await Start();
            var (prior, console) = (Globals.VbtcV2DkgAttestationHeight, Console.Out);
            try
            {
                Globals.VbtcV2DkgAttestationHeight = 1;
                Globals.ContractTextReadCountHeight = Tip + 1;
                var (uid, by) = (NewUid(), Casters[0]);
                var code = FailingWithoutWhatItAskedFor(what switch
                {
                    "a token" => VbtcTestContracts.TokenContractData(uid, by.Address, 1_000),
                    "a plain contract" => Plain(uid, by),
                    "a V1 contract" => V1Body(uid, by),
                    _ => VaultBody(uid, by),
                });
                var tx = what != "a token" ? Mint(uid, code, by) : Signed(new VfxTx
                {
                    ToAddress = by.Address, TransactionType = TransactionType.FTKN_MINT,
                    Data = Newtonsoft.Json.JsonConvert.SerializeObject(new[] { new { Function = "TokenDeploy()", ContractUID = uid, Data = code, MD5List = "NA" } }),
                }, by);
                async Task<string> Judged()
                {
                    using var block = ContractReadWork.BeginBlock();
                    try { return (await TransactionValidatorService.VerifyTX(tx, blockVerify: true, blockHeight: Tip + 1, blockTimestamp: TimeUtil.GetTime())).Item1 ? "taken" : "refused"; }
                    catch (NodeStateFaultException) { return "no verdict"; }
                }
                async Task<(T Result, int Met)> WithoutMemory<T>(Func<Task<T>> act)
                {
                    var none = new NoMemoryAtTheMark();
                    LedgerIntegrityRules.ForgetStoredFeatureReads();
                    TrilliumRepl.RunForTests = _ => Console.SetOut(none);
                    try { return (await act(), none.Met); }
                    finally { TrilliumRepl.RunForTests = null; Console.SetOut(console); }
                }

                Assert.Equal(valid ? "taken" : "refused", await Judged());
                var (said, met) = await WithoutMemory(Judged);
                Assert.True(met > 0);
                Assert.Equal("no verdict", said);

                var (tip, block) = (Tip, NextBlock(null, null, tx));
                (var taken, met) = await WithoutMemory(() => BlockValidatorService.ValidateBlock(Relayed(block), false));
                Assert.True(met > 0);
                Assert.Equal((false, tip, false), (taken, Tip, BlockValidatorService.WasRefusedForItsContents(block.Height, block.Hash)));
                taken = await BlockValidatorService.ValidateBlock(Relayed(block), false);
                Assert.Equal((valid, valid ? tip + 1 : tip, !valid), (taken, Tip, BlockValidatorService.WasRefusedForItsContents(block.Height, block.Hash)));
            }
            finally { Globals.VbtcV2DkgAttestationHeight = prior; TrilliumRepl.RunForTests = null; Console.SetOut(console); }
        }

        /// <summary>
        /// Text the code hands back is held by who reads it, and no rule bounds it below the height that counts it. Past what a judged read may hand
        /// back from that height on, a lack of memory is answered as before: a node with little of it stops at no such block.
        /// </summary>
        [Theory]
        [InlineData(20, "no verdict")]                                                                                   // some 8 million characters
        [InlineData(50, "taken")]                                                                                        // some 20 million
        public async Task ALackOfMemory_AfterMoreTextThanAJudgedReadMayHandBack_IsAnsweredAsBefore(int royalties, string expected)
        {
            await Start();
            Globals.ContractTextReadCountHeight = Tip + 5;
            var uid = NewUid();
            var tx = Mint(uid, Returning(uid, Casters[0], Times(royalties, FeatureName.Royalty), 300_000), Casters[0]);
            async Task<string> Judged()
            {
                using var block = ContractReadWork.BeginBlock();
                try { return (await TransactionValidatorService.VerifyTX(tx, blockVerify: true, blockHeight: Tip + 1, blockTimestamp: TimeUtil.GetTime())).Item1 ? "taken" : "refused"; }
                catch (NodeStateFaultException) { return "no verdict"; }
            }
            var (reads, last) = (0, 0);                                                                                   // the last run of the first read
            TrilliumRepl.RunForTests = text => { if (text.Contains("SmartContractUID =")) reads++; if (reads == 1) last++; };
            try { Assert.Equal("taken", await Judged()); }
            finally { TrilliumRepl.RunForTests = null; }
            Assert.True(last > royalties);
            var (during, _, met) = await WhileRunsMeet("memory", last, last, Judged);
            Assert.Equal(1, met);
            Assert.Equal(expected, during);
        }

        /// <summary>
        /// What this node asks for itself about a vault the chain watches is answered during a fault of its disk as it is about any other contract:
        /// a wallet's list, an API route and a ceremony get an answer, not an error.
        /// </summary>
        [Theory]
        [InlineData("disk", true)]
        [InlineData("disk", false)]
        [InlineData("memory", true)]
        [InlineData("memory", false)]
        public async Task WhatThisNodeAsksForItselfAboutAVault_IsAnsweredDuringAFault(string fault, bool watched)
        {
            await Start();
            Globals.BitcoinAttestationHeight = Globals.ContractTextReadCountHeight = 1;
            var (first, second) = (Watched(Casters[0], watched), Watched(Casters[0], watched));
            Assert.False(ContractReadScope.ReadsForTheChain);
            var (kind, _, met) = await WhileRunsMeet(fault, 1, int.MaxValue, () => Task.FromResult(VerifiedXCore.Bitcoin.Services.VBTCService.ResolveContractIsS3C(first)));
            Assert.True(met > 0);
            Assert.False(kind);
            (var holders, _, met) = await WhileRunsMeet(fault, 1, int.MaxValue, () => Task.FromResult(VerifiedXCore.Bitcoin.Services.VBTCService.ResolveContractSnapshot(second)));
            Assert.True(met > 0);
            Assert.Empty(holders);
        }

        /// <summary>
        /// A block whose votes name an epoch no node can hold the block of is refused for its contents, so its producer is left out of the next
        /// rounds: were it judged by no node, the same producer could be chosen for it again and again.
        /// </summary>
        [Theory]
        [InlineData(50, 200_000_000_000_000_000)]
        [InlineData(10, 999_999_999_999_999_999)]
        public async Task ABlockWithAVoteForAnEpochNoNodeHolds_IsRefusedForItsContents(long epochBlocks, long epoch)
        {
            await Start();
            var prior = (Globals.FinalityVoteHeight, Globals.FinalityEpochBlocks, Globals.BitcoinAttestationRecordHeight);
            try
            {
                (Globals.FinalityVoteHeight, Globals.FinalityEpochBlocks, Globals.BitcoinAttestationRecordHeight) = (1, epochBlocks, 1);
                ConsensusMessageFormatter.UseGenesisForTests(new string('b', 64));
                var hash = new string('a', 64);
                Assert.True(FinalityVote.HeightOf(epoch) < 0);
                var vote = new FinalityVote
                {
                    ChainId = ConsensusMessageFormatter.ChainIdAt(FinalityVote.HeightOf(epoch)), SourceEpoch = 1, SourceHash = hash, TargetEpoch = epoch, TargetHash = hash,
                    TargetCommitment = hash, Voter = "xNoSeatAndNoBond",
                };
                var votes = VerifiedXCore.Bitcoin.Attestation.BtcAttestTxValidator.Create(TransactionType.FINALITY_VOTES, Finality.ToData(new[] { new FinalityVotePool.Received(vote, "none") }));
                var (tip, block) = (Tip, NextBlock(null, null, votes));
                Assert.False(await BlockValidatorService.ValidateBlock(Relayed(block), false));
                Assert.Equal((tip, true), (Tip, BlockValidatorService.WasRefusedForItsContents(block.Height, block.Hash)));
            }
            finally
            {
                ConsensusMessageFormatter.ForgetGenesisForTests();
                (Globals.FinalityVoteHeight, Globals.FinalityEpochBlocks, Globals.BitcoinAttestationRecordHeight) = prior;
            }
        }
    }
}
