using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Models.SmartContracts;
using VerifiedXCore.Privacy;
using VerifiedXCore.Services;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A transaction names no more contracts than its kind does when a wallet or caster makes it
    /// (TransactionValidatorService.ContractsNamedRefusal). A pool unlock, an exit to Bitcoin, and an exit's completion or
    /// failure name the vault of each lock they draw on. One of these naming more than another kind may is judged first by
    /// its sender, refused for it in the committee check's own words when the sender is not a committee caster; from a
    /// caster it names only the vaults of its own entries, and no more than its kind can draw on, before any is looked up.
    /// </summary>
    public partial class BtcAttest12_BridgeExitTests
    {
        private readonly long _priorContractsNamed = Globals.TransparentContractsNamedHeight;

        private static async Task<((bool Ok, string Why) Verdict, int Reads)> HeaderReadsOf(Func<Task<(bool, string)>> work)
        {
            var reads = 0;
            var prior = SmartContractStateTrei.HeaderReadForTests;
            SmartContractStateTrei.HeaderReadForTests = _ => System.Threading.Interlocked.Increment(ref reads);
            try { return (await work(), reads); }
            finally { SmartContractStateTrei.HeaderReadForTests = prior; }
        }

        /// <summary>Refused for <paramref name="because"/> in a block and at admission, without one contract header read.</summary>
        private async Task RefusedForNamesWithoutReads(VfxTx tx, string because)
        {
            foreach (var work in new Func<Task<(bool, string)>>[] { () => Verify(tx, Tip + 1), () => TransactionValidatorService.VerifyTX(tx) })
            {
                var ((ok, why), reads) = await HeaderReadsOf(work);
                Assert.False(ok, $"accepted; expected: {because}");
                Assert.Contains(because, why);
                Assert.Equal(0, reads);
            }
        }

        /// <summary>Accepted at admission and in a block, and proposed by the block builder.</summary>
        private async Task AcceptedEverywhere(VfxTx tx, string what)
        {
            var (admitted, admittedWhy) = await TransactionValidatorService.VerifyTX(tx);
            Assert.True(admitted, $"{what} at admission: {admittedWhy}");
            var (inBlock, inBlockWhy) = await Verify(tx, Tip + 1);
            Assert.True(inBlock, $"{what} in a block: {inBlockWhy}");
            tx.TransactionRating = TransactionRating.A;
            TransactionData.GetPool().InsertSafe(tx);
            try { Assert.Contains(await TransactionData.ProcessTxPool(), t => t.Hash == tx.Hash); }
            finally { TransactionData.GetPool().DeleteMany(t => t.Hash == tx.Hash); }
        }

        /// <summary><paramref name="tx"/>'s Data with one more contract field, naming a contract nobody made, signed again by <paramref name="by"/>.</summary>
        private static VfxTx NamingOneMore(VfxTx tx, V by)
        {
            var data = JObject.Parse(tx.Data!);
            data["Memo"] = new JObject { ["SmartContractUID"] = "abc:1" };
            return SignedBy(by, by.Address, tx.TransactionType, data, free: true);
        }

        private static VfxTx Resigned(VfxTx tx, V by) => SignedBy(by, by.Address, tx.TransactionType, JObject.Parse(tx.Data!), free: true);

        private static string NamesAtMost(TransactionType type) =>
            $"{TransactionValidatorService.ContractsNamedPrefix}a {type} transaction names at most {PrivateTransactionValidatorService.MaxContractsNamed} contracts.";

        private static string OnlyItsVaults(TransactionType type) =>
            $"{TransactionValidatorService.ContractsNamedPrefix}a {type} transaction names only the vaults of its entries.";

        /// <summary>Six vaults (more than the count of four), a lock of <paramref name="each"/> on each.</summary>
        private async Task<(string LockId, string Vault, decimal Amount)[]> LocksOnSixVaults(bool watched, decimal each)
        {
            var count = PrivateTransactionValidatorService.MaxContractsNamed + 2;
            var vaults = new List<string>();
            for (var i = 0; i < count; i++)
            {
                var vault = await CreateVault(watched ? H1 + 1 + i : H1 - 50 + i);
                if (watched) await Deposit(vault.Script, 1_000_000);
                vaults.Add(vault.Uid);
            }
            if (!watched) await Start();
            var allocations = new (string LockId, string Vault, decimal Amount)[count];
            for (var i = 0; i < count; i++)
                allocations[i] = (await Lock(vaults[i], each), vaults[i], each);
            return allocations;
        }

        [Fact]
        public async Task AnExitAndAPoolUnlockOnSixVaults_AreTakenFromACaster_AndRefusedFromAnyoneElseForTheSender_BeforeAnyIsLookedUp()
        {
            try
            {
                await Start();
                var allocations = await LocksOnSixVaults(watched: true, 0.002M);
                var outsider = NewKey();
                StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = outsider.Address, Balance = 1M, Nonce = 0 });
                Globals.TransparentContractsNamedHeight = Tip + 1;

                var exit = Exit(NewBurn(), BtcDest, allocations);
                Assert.Equal(allocations.Length, LedgerIntegrityRules.ReferencedContractUids(exit, anyValue: true).Count);
                var unlock = SignedBy(Caster, Caster.Address, TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK, new
                {
                    Function = "VBTCBridgePoolUnlock()", TotalAmount = 0.001M * allocations.Length, TotalAmountSats = 100_000L * allocations.Length,
                    VfxDestinationAddress = Minter.Address, ExitBurnTxHash = NewBurn(),
                    Allocations = allocations.Select(a => new PoolUnlockAllocation { LockId = a.LockId, SmartContractUID = a.Vault, UnlockAmount = 0.001M }).ToList(),
                }, free: true);

                // From outside the committee: refused for its sender, in the committee check's words, with not one contract read.
                foreach (var tx in new[] { Resigned(exit, outsider), Resigned(unlock, outsider) })
                {
                    await RefusedForNamesWithoutReads(tx, BridgeTxRules.SubmitterNotInCommitteeReason);
                    var (_, why) = await Verify(tx, Tip + 1);
                    Assert.Equal(BridgeTxRules.SubmitterNotInCommitteeReason, why);
                    Assert.True(BridgeCasterConsensus.IsCommitteeRefusal(why));
                }

                // From the caster, naming a contract outside its allocations: refused with not one read.
                await RefusedForNamesWithoutReads(NamingOneMore(exit, Caster), OnlyItsVaults(TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC));
                await RefusedForNamesWithoutReads(NamingOneMore(unlock, Caster), OnlyItsVaults(TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK));

                // From the caster as it makes them: taken at admission, in a block and by the builder.
                await AcceptedEverywhere(unlock, "the pool unlock");
                await AcceptedEverywhere(exit, "the exit");
                await Mine(exit);
            }
            finally { Globals.TransparentContractsNamedHeight = _priorContractsNamed; }
        }

        [Fact]
        public async Task AnExitsCompletionAndFailureOnSixVaults_AreTakenFromItsCaster_AndRefusedNamingAnotherContract_BeforeAnyIsLookedUp()
        {
            try
            {
                var allocations = await LocksOnSixVaults(watched: false, 0.002M);
                Globals.TransparentContractsNamedHeight = Tip + 1;
                var paidBurn = NewBurn();
                var paid = await Mine(Exit(paidBurn, BtcDest, allocations));
                var failedBurn = NewBurn();
                var failedExit = await Mine(Exit(failedBurn, BtcDest, allocations.Select(a => (a.LockId, a.Vault, 0.001M)).ToArray()));

                // The completion records one Bitcoin transaction per vault, as the handler sends it.
                var withdrawals = allocations.Select(a => new BtcExitWithdrawalRecord
                {
                    SmartContractUID = a.Vault, Amount = a.Amount, AmountSats = (long)(a.Amount * 100_000_000M), BtcTxHash = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N"),
                }).ToList();
                var completion = SignedBy(Caster, Caster.Address, TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC_COMPLETE, new
                {
                    Function = "VBTCBridgeExitToBTCComplete()", BaseBurnTxHash = paidBurn, BtcTxHash = string.Join(",", withdrawals.Select(w => w.BtcTxHash)),
                    BtcWithdrawals = withdrawals,
                }, free: true);
                var failure = ExitFail(failedBurn, failedExit, allocations.Select(a => (a.LockId, a.Vault, 0.001M)).ToArray());
                Assert.True(LedgerIntegrityRules.ReferencedContractUids(completion, anyValue: true).Count > PrivateTransactionValidatorService.MaxContractsNamed);
                Assert.True(LedgerIntegrityRules.ReferencedContractUids(failure, anyValue: true).Count > PrivateTransactionValidatorService.MaxContractsNamed);

                // Naming a contract outside its entries: refused with not one read.
                await RefusedForNamesWithoutReads(NamingOneMore(completion, Caster), OnlyItsVaults(TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC_COMPLETE));
                await RefusedForNamesWithoutReads(NamingOneMore(failure, Caster), OnlyItsVaults(TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC_FAIL));
                // A completion recording more vaults than the Bitcoin transactions it names: refused, not one contract read
                // and the exit records not searched.
                var more = withdrawals.Append(new BtcExitWithdrawalRecord { SmartContractUID = "abc:1", Amount = 0.001M, AmountSats = 100_000, BtcTxHash = "" }).ToList();
                var tooMany = SignedBy(Caster, Caster.Address, TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC_COMPLETE, new
                {
                    Function = "VBTCBridgeExitToBTCComplete()", BaseBurnTxHash = paidBurn, BtcTxHash = string.Join(",", withdrawals.Select(w => w.BtcTxHash)), BtcWithdrawals = more,
                }, free: true);
                var searched = 0;
                VBTCBridgeBtcExitState.SearchedForTests = _ => searched++;
                try { await RefusedForNamesWithoutReads(tooMany, $"names a vault for each Bitcoin transaction it names, at most {withdrawals.Count}"); }
                finally { VBTCBridgeBtcExitState.SearchedForTests = null; }
                Assert.Equal(0, searched);
                Assert.False(BlockValidatorService.IsStateCorruptionSignal((await Verify(tooMany, Tip + 1)).Why));

                // Entries that are not Bitcoin transaction ids, or the same one again in another spelling, raise the bound by nothing.
                var padded = string.Join(",", withdrawals.Select(w => w.BtcTxHash)
                    .Concat(new[] { "a", "a", new string('z', 64), "0x" + withdrawals[0].BtcTxHash.ToUpperInvariant(), withdrawals[1].BtcTxHash }));
                await RefusedForNamesWithoutReads(SignedBy(Caster, Caster.Address, TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC_COMPLETE, new
                {
                    Function = "VBTCBridgeExitToBTCComplete()", BaseBurnTxHash = paidBurn, BtcTxHash = padded, BtcWithdrawals = more,
                }, free: true), $"names a vault for each Bitcoin transaction it names, at most {withdrawals.Count}");

                // As the caster makes them: taken at admission, in a block and by the builder.
                await AcceptedEverywhere(completion, "the completion");
                await AcceptedEverywhere(failure, "the failure");
            }
            finally { Globals.TransparentContractsNamedHeight = _priorContractsNamed; }
        }

        [Fact]
        public async Task ARetiredCompletionOrFailureOnManyVaults_IsRefusedForItsKind_BeforeTheCommitteeOrTheExitRecordsAreRead_ByTheBuilderToo()
        {
            var priorEnforce = Globals.BitcoinAttestationHeight;
            try
            {
                await Start();
                Globals.TransparentContractsNamedHeight = Tip + 1;
                Globals.BitcoinAttestationHeight = Tip + 1;   // completions and failures no longer accepted from the next block
                var vaults = Enumerable.Range(0, PrivateTransactionValidatorService.MaxContractsNamed + 2).Select(i => $"{i:x}:1").ToList();
                var completion = SignedBy(Caster, Caster.Address, TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC_COMPLETE, new
                {
                    Function = "VBTCBridgeExitToBTCComplete()", BaseBurnTxHash = NewBurn(), BtcTxHash = string.Join(",", vaults.Select(_ => new string('e', 64))),
                    BtcWithdrawals = vaults.Select(v => new BtcExitWithdrawalRecord { SmartContractUID = v, Amount = 0.001M, AmountSats = 100_000, BtcTxHash = new string('e', 64) }).ToList(),
                }, free: true);
                var failure = SignedBy(Caster, Caster.Address, TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC_FAIL, new
                {
                    Function = "VBTCBridgeExitToBTCFail()", BaseBurnTxHash = NewBurn(), ExitTxHash = "", Reason = "test",
                    FailedAllocations = vaults.Select(v => new PoolUnlockAllocation { LockId = "l" + v, SmartContractUID = v, UnlockAmount = 0.001M }).ToList(),
                }, free: true);
                var searched = 0;
                VBTCBridgeBtcExitState.SearchedForTests = _ => searched++;
                try
                {
                    await RefusedForNamesWithoutReads(completion, "Bridge exit completion transactions are no longer accepted");
                    await RefusedForNamesWithoutReads(failure, "Bridge exit failure transactions are no longer accepted");
                    // Nor does the block builder propose either, or search the exit records for them.
                    foreach (var tx in new[] { completion, failure })
                    {
                        tx.TransactionRating = TransactionRating.A;
                        TransactionData.GetPool().InsertSafe(tx);
                    }
                    var (proposed, reads) = await HeaderReadsOf(async () => { var p = await TransactionData.ProcessTxPool(); return (p.Count == 0 || !p.Any(t => t.Hash == completion.Hash || t.Hash == failure.Hash), ""); });
                    Assert.True(proposed.Ok, "the builder proposed a retired completion or failure");
                    Assert.Equal(0, reads);
                    TransactionData.GetPool().DeleteMany(t => t.Hash == completion.Hash || t.Hash == failure.Hash);
                }
                finally { VBTCBridgeBtcExitState.SearchedForTests = null; }
                Assert.Equal(0, searched);
            }
            finally
            {
                Globals.BitcoinAttestationHeight = priorEnforce;
                Globals.TransparentContractsNamedHeight = _priorContractsNamed;
            }
        }

        [Fact]
        public async Task APoolUnlockWhoseAllocationsTakeMoreThanTheLargestPlan_IsRefused_BeforeAnyIsLookedUp()
        {
            try
            {
                await Start();
                Globals.TransparentContractsNamedHeight = Tip + 1;
                // Hundreds of allocations on made-up vaults, each just a vault: more bytes than any plan the casters make.
                var allocations = Enumerable.Range(0, 360).Select(i => new PoolUnlockAllocation { LockId = "l", SmartContractUID = $"{i:x}:1", UnlockAmount = 0.00000001M }).ToList();
                Assert.True(BridgePoolUnlockService.PlanBytes(allocations) > BridgePoolUnlockService.MaxPlanBytes);
                var unlock = SignedBy(Caster, Caster.Address, TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK, new
                {
                    Function = "VBTCBridgePoolUnlock()", TotalAmount = 0.0000036M, TotalAmountSats = 360L, VfxDestinationAddress = Minter.Address, ExitBurnTxHash = NewBurn(),
                    Allocations = allocations,
                }, free: true);
                Assert.True(TransactionValidatorService.VerifyTXSize(unlock, LedgerIntegrityRules.DefaultMaxTxSizeBytes));
                await RefusedForNamesWithoutReads(unlock, $"allocations take at most {BridgePoolUnlockService.MaxPlanBytes} bytes");
            }
            finally { Globals.TransparentContractsNamedHeight = _priorContractsNamed; }
        }
    }
}
