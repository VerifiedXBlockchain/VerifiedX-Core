using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Models.SmartContracts;
using VerifiedXCore.Services;
using VerifiedXCore.Trillium;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A contract's code this node runs for itself (its wallet, an API request, another node or a shop asks) runs within the
    /// limits of one read, whoever asks: over them it is no vault to this node, and nothing else fails for it. Only a block's
    /// judgement and apply read without those limits, where they say so.
    /// </summary>
    public class ContractOwnReadsTests : MembershipChainTestBase
    {
        private readonly (long, long, long) _prior = (Globals.ContractTextReadCountHeight, Globals.PathAuditRulesHeight, Globals.ContractRunLimitsHeight);

        public ContractOwnReadsTests()
        {
            (Globals.ContractTextReadCountHeight, Globals.PathAuditRulesHeight, Globals.ContractRunLimitsHeight) = (long.MaxValue, 1, 1); // the limits hold before the height too
            SmartContractMain.ForgetRefusedReads();
        }

        public override void Dispose()
        {
            SmartContractMain.DecompileForTests = null;
            (Globals.ContractTextReadCountHeight, Globals.PathAuditRulesHeight, Globals.ContractRunLimitsHeight) = _prior;
            SmartContractMain.ForgetRefusedReads();
            base.Dispose();
        }

        private static int _uids;
        private static string NewUid() => $"0e{System.Threading.Interlocked.Increment(ref _uids):x30}:{TimeUtil.GetTime()}";

        private static string Stored(string uid, string body, V owner, V holder)
        {
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
            {
                SmartContractUID = uid, ContractData = body, MinterAddress = owner.Address, OwnerAddress = owner.Address,
                SCStateTreiTokenizationTXes = new List<SmartContractStateTreiTokenizationTX> { new() { FromAddress = "+", ToAddress = holder.Address, Amount = 1M } },
            });
            return uid;
        }

        private static string Vault(string uid, V owner) => VbtcTestContracts.VaultContractData(uid, owner.Address, "bc1q" + uid[..32].PadLeft(38, '4'));

        /// <summary>The same vault, whose code works through so much text in each run that a read of it passes the limits; each run alone keeps its own.</summary>
        private static string HeavyVault(string uid, V owner) => OverTheReadLimits(Vault(uid, owner));

        internal static string OverTheReadLimits(string body)
        {
            var source = NEW29_ContractCodeTests.Source(body);
            var heavy = new Regex(@"function GetNFTId\(\)[^{]*\{").Replace(source, id =>
                "var Long = \"x\"\n" + string.Concat(Enumerable.Repeat("Long = Long + Long\n", 21)) + id.Value + "\nvar w = \"\"\n" + string.Concat(Enumerable.Repeat("w = Long + \"\"\n", 14)));
            Assert.NotEqual(source, heavy);
            return NEW29_ContractCodeTests.Body(heavy);
        }

        private static ConcurrentDictionary<string, int> CountReads()
        {
            var reads = new ConcurrentDictionary<string, int>();
            SmartContractMain.DecompileForTests = body => reads.AddOrUpdate(body, 1, (_, n) => n + 1);
            return reads;
        }

        /// <summary>Every route that reads a stored contract for this node, or for a peer that names it, answers as for one that is no vault, and the code is not run again and again for it.</summary>
        [Fact]
        public async Task AContractOverTheLimits_IsNoVaultToThisNode_WhoeverAsks_AndIsNotReadForEach()
        {
            await Start();
            var (owner, holder) = (Casters[0], Casters[1]);
            var (good, heavy) = (NewUid(), NewUid());
            Stored(good, Vault(good, owner), owner, holder);
            Stored(heavy, HeavyVault(heavy, owner), owner, holder);
            var body = SmartContractStateTrei.GetSmartContractState(heavy)!.ContractData;
            var reads = CountReads();
            Assert.Throws<ContractReadLimitException>(() => SmartContractMain.GenerateSmartContractInMemory(body));
            Assert.Throws<ContractReadLimitException>(() => SmartContractMain.GenerateSmartContractInMemory(body));
            Assert.Equal(1, reads[body]);

            foreach (var (uid, vault) in new[] { (good, true), (heavy, false) })
            {
                Assert.Equal(vault, VBTCService.IsVbtcV2Contract(SmartContractStateTrei.GetSmartContractState(uid)));
                Assert.False(VBTCService.IsVbtcV1Contract(SmartContractStateTrei.GetSmartContractState(uid)));
                Assert.Equal(vault, VBTCChainView.GetVault(uid) != null);
                Assert.Equal(vault, FrostDkgGuard.ResolveOnChainGroupPublicKey(uid) != "");
                Assert.Equal(vault, FrostSigningAuthorization.ResolveDepositAddressForContract(uid) != null);
            }
            Assert.Equal(1, reads[body]);
            SmartContractMain.ForgetRefusedReads();                                                                  // as when the time a stop is kept has passed
            Assert.False(VBTCService.IsVbtcV2Contract(SmartContractStateTrei.GetSmartContractState(heavy)));
            Assert.Null(VBTCChainView.GetVault(heavy));
            Assert.Equal(1, reads[body]);
        }

        /// <summary>One such contract among those an address holds, or on the whole chain, leaves the others listed, and what it holds on them to spend.</summary>
        [Fact]
        public async Task ListsOfVaults_PassOverAContractOverTheLimits()
        {
            await Start();
            var (owner, holder) = (Casters[0], Casters[1]);
            var (good, heavy) = (NewUid(), NewUid());
            Stored(heavy, HeavyVault(heavy, owner), owner, holder);
            Stored(good, Vault(good, owner), owner, holder);
            var body = SmartContractStateTrei.GetSmartContractState(heavy)!.ContractData;
            var reads = CountReads();
            for (var i = 0; i < 2; i++)
            {
                Assert.Equal(good, Assert.Single(VBTCChainView.VaultsFor(holder.Address, out var complete)));
                Assert.True(complete);
                var (owned, all) = (new List<string>(), new List<string>());
                Assert.Null(VBTCChainView.ForEachVault(owner.Address, null, v => owned.Add(v.SmartContractUID)));
                Assert.Null(VBTCChainView.ForEachVault(null, null, v => all.Add(v.SmartContractUID)));
                Assert.Equal(good, Assert.Single(owned));
                Assert.Contains(good, all);
                Assert.DoesNotContain(heavy, all);
                var plan = await VBTCService.BuildTransferAllocationPlan(holder.Address, 0.5M);
                Assert.True(plan.Ok, plan.Error);
                Assert.Equal(good, Assert.Single(plan.Allocations).SCUID);
            }
            Assert.Equal(1, reads[body]);
        }

        /// <summary>A wallet that holds one takes up its other vaults when it starts, and reads it once.</summary>
        [Fact]
        public async Task AWalletThatHoldsOne_StartsWithItsOtherVaults()
        {
            await Start();
            var (owner, holder) = (Casters[0], NewKey());
            AccountData.GetAccounts().InsertSafe(new Account { Address = holder.Address, PublicKey = holder.Pub, PrivateKey = "00", Balance = 0M });
            var (heavy, good) = (NewUid(), NewUid());
            Stored(heavy, HeavyVault(heavy, owner), owner, holder);
            Stored(good, Vault(good, owner), owner, holder);
            var body = SmartContractStateTrei.GetSmartContractState(heavy)!.ContractData;
            var reads = CountReads();
            var (_, involved, created, _) = await VBTCService.BackfillLocalVBTCContracts();
            Assert.Equal((2, 1), (involved, created));
            Assert.NotNull(VBTCContractV2.GetContract(good));
            Assert.Null(VBTCContractV2.GetContract(heavy));
            Assert.Equal(1, reads[body]);
        }

        /// <summary>
        /// What this node made of the contract for itself is taken by no block: judged or applied below the height, it is the vault it is on
        /// every node, however often this one was asked before.
        /// </summary>
        [Fact]
        public async Task ABlockTakesNoneOfThisNodesOwnAnswers()
        {
            await Start();
            var uid = NewUid();
            Stored(uid, HeavyVault(uid, Casters[0]), Casters[0], Casters[1]);
            var state = SmartContractStateTrei.GetSmartContractState(uid)!;
            for (var i = 0; i < 4; i++)
            {
                Assert.False(VBTCService.IsVbtcV2Contract(state));
                Assert.Null(VBTCChainView.FromState(state));
                Assert.Throws<ContractReadLimitException>(() => SmartContractMain.GenerateSmartContractInMemory(state.ContractData));
                SmartContractMain.ForgetRefusedReads();                                                              // as when the time it is kept has passed
            }
            using (ContractReadScope.Suspend())
            using (ContractClock.ForBlock(TimeUtil.GetTime(), Tip + 1))
            {
                Assert.True(VBTCService.IsVbtcV2Contract(state));
                Assert.NotNull(VBTCChainView.FromState(state));
            }
        }

        /// <summary>
        /// A vault the chain watches stays one to this node, on both sides of the height, however much its code counts: it was made when a
        /// read counted less, and its holders' coins are signed for, listed, restored and sent by what this node reads of it.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AWatchedVaultOverTheLimits_StaysAVaultToThisNode(bool fromTheHeight)
        {
            var prior = (Globals.StoredReadBudgetHeight, Globals.VbtcV1RetirementHeight, Globals.StoredBodyReadCountHeight);
            await Start();
            try
            {
                Globals.StoredReadBudgetHeight = Globals.VbtcV1RetirementHeight = Globals.StoredBodyReadCountHeight = 1;
                if (fromTheHeight) Globals.ContractTextReadCountHeight = 1;
                var (owner, holder, uid) = (Casters[0], NewKey(), NewUid());
                AccountData.GetAccounts().InsertSafe(new Account { Address = holder.Address, PublicKey = holder.Pub, PrivateKey = "00", Balance = 0M });
                Stored(uid, HeavyVault(uid, owner), owner, holder);
                BtcAttestStore.SaveScript(new VaultDepositScriptRow { ScriptHex = uid[..32], SmartContractUID = uid, KeyUID = uid, Holders = new List<string>(), MinSigners = 1, CreatedAtVfxHeight = 1 });
                var state = SmartContractStateTrei.GetSmartContractState(uid)!;
                Assert.Throws<ContractReadLimitException>(() => SmartContractMain.GenerateSmartContractInMemory(state.ContractData)); // for its code alone, whoever's it is

                Assert.NotEqual("", FrostDkgGuard.ResolveOnChainGroupPublicKey(uid));
                Assert.NotNull(FrostSigningAuthorization.ResolveDepositAddressForContract(uid));
                Assert.NotEmpty(VBTCService.ResolveContractSnapshot(uid));
                Assert.NotNull(VBTCChainView.GetVault(uid));
                Assert.Equal(uid, Assert.Single(VBTCChainView.VaultsFor(holder.Address, out _)));
                Assert.Equal(uid, AccountData.ReadForRestore(uid, state.ContractData).SmartContractUID);
                Assert.Equal((1, 1), (await VBTCService.BackfillLocalVBTCContracts()) is var (_, involved, created, _) ? (involved, created) : default);
                Assert.NotNull(VBTCContractV2.GetContract(uid));

                // Nor is a transaction that names it refused at admission for that.
                var names = new Transaction { FromAddress = owner.Address, ToAddress = holder.Address, Amount = 0.1M, TransactionType = TransactionType.TX, Timestamp = TimeUtil.GetTime(), Fee = 0.00000100M, Data = Newtonsoft.Json.JsonConvert.SerializeObject(new { ContractUID = uid }) };
                names.Fee = VerifiedXCore.Services.FeeCalcService.CalculateTXFee(names);
                names.Build();
                names.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(names.Hash, owner.Key, owner.Pub);
                var (ok, why) = await TransactionValidatorService.VerifyTX(names);
                Assert.True(ok, why);
            }
            finally { (Globals.StoredReadBudgetHeight, Globals.VbtcV1RetirementHeight, Globals.StoredBodyReadCountHeight) = prior; }
        }

        /// <summary>
        /// The withdrawal store worked out again from the chain counts the voters of a vault as the applies of its blocks did, for one over
        /// the limits of this node's own reads too.
        /// </summary>
        [Fact]
        public async Task ARebuiltWithdrawalStore_ReadsAVaultAsItsBlocksDid()
        {
            await Start();
            var (uid, another) = (NewUid(), NewUid());                                                              // alike, and each read for the first time where it is asked
            foreach (var vault in new[] { uid, another }) Stored(vault, HeavyVault(vault, Casters[0]), Casters[0], Casters[1]);
            List<string> applied, rebuilt = new();
            using (ContractReadScope.Suspend())
            using (ContractClock.ForBlock(TimeUtil.GetTime(), Tip + 1)) applied = VBTCService.ResolveContractSnapshot(uid);
            Assert.NotEmpty(applied);
            VBTCWithdrawalStoreRebuildService.BlockScannedForTests = _ => rebuilt = VBTCService.ResolveContractSnapshot(another);
            try { Assert.True((await VBTCWithdrawalStoreRebuildService.RebuildFromChainAsync("test")).Success); }
            finally { VBTCWithdrawalStoreRebuildService.BlockScannedForTests = null; }
            Assert.Equal(applied, rebuilt);
        }

        /// <summary>A read this node's limits do not stop answers as one without them; code that fails for its own reasons fails as before.</summary>
        [Fact]
        public void WhatTheLimitsDoNotStop_IsReadAsBefore()
        {
            var uid = NewUid();
            var body = Vault(uid, Casters[0]);
            string Read() => Regex.Replace(Newtonsoft.Json.JsonConvert.SerializeObject(SmartContractMain.GenerateSmartContractInMemory(body)), "\"AssetId\":\"[^\"]*\"", ""); // made anew by each read
            string unlimited;
            using (ContractReadScope.Suspend()) unlimited = Read();
            Assert.Equal(unlimited, Read());
            var fails = NEW29_ContractCodeTests.Body("let broken = = (");
            Assert.IsNotType<ContractReadLimitException>(Assert.ThrowsAny<Exception>(() => SmartContractMain.GenerateSmartContractInMemory(fails)));
        }

        /// <summary>
        /// Reading without the limits of a read is for the judging and applying of blocks, and for what must tell the same as they did: each
        /// place that does is one of these. A new one fails here.
        /// </summary>
        [Fact]
        [Trait("Category", "CodeRules")]
        public void OnlyBlocksAreReadWithoutTheLimits()
        {
            Assert.Equal(new[]
            {
                "AuditReplayScanService.cs", "AuditReplayScanService.cs", // CheckTransaction, ScanChain: a scan of the chain an operator runs
                "BlockValidatorService.cs", "BlockValidatorService.cs", // ValidateBlock, ValidateBlockForTask
                "FundLossHistoryScanService.cs",                        // Describe, another
                "SmartContractMain.cs",                                 // ReadStored, a watched vault as its apply read it
                "StateData.cs", "StateData.cs",                         // UpdateTreis, UpdateTreiFromReserve
                "TransactionValidatorService.cs",                       // VerifyTX, below Globals.StoredReadBudgetHeight
                "VBTCChainView.cs",                                     // ReadCode, in a block, or a watched vault as its apply read it
                "VBTCWithdrawalStoreRebuildService.cs",                 // the store worked out again as the applies did
            }, FilesWith(@"ContractReadScope\.Suspend\(").Where(f => f != "ContractReadBudget.cs"));
        }

        /// <summary>
        /// A contract in state is read by SmartContractMain.ReadStored, which knows a vault the chain watches: each place that reads its code
        /// another way is one of these. A new one fails here.
        /// </summary>
        [Fact]
        [Trait("Category", "CodeRules")]
        public void AContractInState_IsReadAsWhatItIs()
        {
            Assert.Equal(new[]
            {
                "LedgerIntegrityRules.cs",                                           // a sold contract, judged
                "SmartContractMain.cs",                                              // ReadStored
                "TransactionValidatorService.cs", "TransactionValidatorService.cs",  // a V1 vBTC contract, judged
                "VBTCChainView.cs",                                                  // ReadCode, a watched vault as its apply read it
                "VBTCService.cs", "VBTCService.cs",                                  // whether it is a V2 vault, or a V1 contract
            }, FilesWith(@"(?m)^(?!\s*///).*\bGenerateSmartContractInMemory\([^)\n]*[cC]ontractData"));
        }

        /// <summary>The files of the node that <paramref name="code"/> matches in, each as often as it does.</summary>
        private static IEnumerable<string> FilesWith(string code)
        {
            var root = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(System.IO.Path.GetDirectoryName(ThisFile()))!, "VerifiedXCore");
            return System.IO.Directory.EnumerateFiles(root, "*.cs", System.IO.SearchOption.AllDirectories)
                .Where(f => !f.Contains($"{System.IO.Path.DirectorySeparatorChar}obj{System.IO.Path.DirectorySeparatorChar}"))
                .SelectMany(f => Regex.Matches(System.IO.File.ReadAllText(f), code).Select(_ => System.IO.Path.GetFileName(f)))
                .OrderBy(f => f, StringComparer.Ordinal);
        }

        private static string ThisFile([CallerFilePath] string path = "") => path;
    }
}
