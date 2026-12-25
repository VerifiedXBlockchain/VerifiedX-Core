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
    }
}
