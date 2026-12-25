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
    }
}
