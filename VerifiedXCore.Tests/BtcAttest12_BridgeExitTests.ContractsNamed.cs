using System;
using System.Linq;
using System.Threading.Tasks;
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
    /// From Globals.TransparentContractsNamedHeight a transaction names no more contracts than its kind does when a wallet
    /// or caster makes it (TransactionValidatorService.ContractsNamedRefusal). An exit to Bitcoin or a pool unlock names the
    /// vault of each lock it draws on, as many as fit: it is not counted when a caster of the bridge's committee sends it,
    /// and from anybody else it is held to the count every other kind is held to, before one contract is looked up.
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

        [Fact]
        public async Task FromTheHeight_AnExitOnMoreVaultsThanTheCount_IsTakenFromACaster_AndRefusedFromAnyoneElse_BeforeAnyIsLookedUp()
        {
            try
            {
                await Start();
                var vaultCount = PrivateTransactionValidatorService.MaxContractsNamed + 2;
                var allocations = new (string LockId, string Vault, decimal Amount)[vaultCount];
                for (var i = 0; i < vaultCount; i++)
                {
                    var vault = await CreateVault(H1 + 1 + i);
                    await Deposit(vault.Script, 1_000_000);
                    allocations[i] = (await Lock(vault.Uid, 0.002M), vault.Uid, 0.002M);
                }
                var outsider = NewKey();
                StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = outsider.Address, Balance = 1M, Nonce = 0 });
                VfxTx From(V sender, string burn)
                {
                    var exit = Exit(burn, BtcDest, allocations);
                    return SignedBy(sender, sender.Address, TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC, Newtonsoft.Json.JsonConvert.DeserializeObject(exit.Data!)!, free: true);
                }
                var countReason = $"A {TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC} transaction names at most {PrivateTransactionValidatorService.MaxContractsNamed} contracts.";
                Assert.Equal(vaultCount, LedgerIntegrityRules.ReferencedContractUids(From(outsider, NewBurn()), anyValue: true).Count);

                // Below the height an exit from outside the committee is not judged by the count.
                Globals.TransparentContractsNamedHeight = Tip + 2;
                var below = From(outsider, NewBurn());
                foreach (var work in new Func<Task<(bool, string)>>[] { () => Verify(below, Tip + 1), () => TransactionValidatorService.VerifyTX(below) })
                {
                    var ((_, why), reads) = await HeaderReadsOf(work);
                    Assert.DoesNotContain(countReason, why ?? "");
                    Assert.True(reads > 0);
                }

                // From the height: from outside the committee, refused for the count with not one contract read.
                Globals.TransparentContractsNamedHeight = Tip + 1;
                var outside = From(outsider, NewBurn());
                foreach (var work in new Func<Task<(bool, string)>>[] { () => Verify(outside, Tip + 1), () => TransactionValidatorService.VerifyTX(outside) })
                {
                    var ((ok, why), reads) = await HeaderReadsOf(work);
                    Assert.False(ok);
                    Assert.Contains(countReason, why);
                    Assert.Equal(0, reads);
                }
                // A pool unlock on the same locks, from outside the committee, the same.
                var unlock = SignedBy(outsider, outsider.Address, TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK, new
                {
                    Function = "VBTCBridgePoolUnlock()", TotalAmount = 0.002M * vaultCount, TotalAmountSats = 200_000L * vaultCount, VfxDestinationAddress = outsider.Address,
                    ExitBurnTxHash = NewBurn(), Allocations = allocations.Select(a => new { a.LockId, UnlockAmount = a.Amount, SmartContractUID = a.Vault }).ToArray(),
                }, free: true);
                foreach (var work in new Func<Task<(bool, string)>>[] { () => Verify(unlock, Tip + 1), () => TransactionValidatorService.VerifyTX(unlock) })
                {
                    var ((ok, why), reads) = await HeaderReadsOf(work);
                    Assert.False(ok);
                    Assert.Contains($"A {TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK} transaction names at most", why);
                    Assert.Equal(0, reads);
                }

                // From the committee's caster the exit is taken, at admission and in a block, and mined.
                var fromCaster = From(Caster, NewBurn());
                var (admitted, admittedWhy) = await TransactionValidatorService.VerifyTX(fromCaster);
                Assert.True(admitted, admittedWhy);
                await Mine(fromCaster);
            }
            finally { Globals.TransparentContractsNamedHeight = _priorContractsNamed; }
        }
    }
}
