using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From WithdrawalMatchBudgetHeight matching a row counts one more for every 16 outputs its open kept payments pay its address: vaults
    /// whose kept payments hold thousands of outputs to two addresses, and a block of requests to those addresses by turns (each row makes
    /// the views of its address again), are stopped by the count, not by time: the outputs viewed stay within 16 for every unit counted, and
    /// one row's views a vault past it. The count is the same from a cold cache as from a warm one.
    /// </summary>
    public partial class VaultReadsOncePerPassTests
    {
        [Fact]
        public async Task RowsToAddressesOfManyKeptOutputs_CountThoseOutputs_SoTheBlockIsStoppedByTheCount_ColdOrWarm()
        {
            const int vaults = 4, payments = 2, outputs = 3_100, requests = 400; // the vault's read (390 units) within its share (500)
            var prior = BudgetHeights();
            try
            {
                await Start();
                BudgetFrom(true, blockBudget: 5_000);
                var made = new List<(string Uid, string[] Addresses)>();
                for (var v = 0; v < vaults; v++)
                {
                    var vault = await CreateVault(Tip + 1, keyHolders: Signers);
                    await OwnerBalanceHeld(vault.Uid, vault.Script); // its coin held: the requests wait for coins
                    var addresses = new[] { AnyAddress(), AnyAddress() };
                    var scripts = addresses.Select(a => ScriptOf(a).ToHex()).ToArray();
                    StateWriteContext.SetHeight(Tip);
                    for (var p = 0; p < payments; p++)
                        BtcAttestStore.SavePayment(new VaultPaymentRow
                        {
                            Txid = NBitcoin.Crypto.Hashes.DoubleSHA256(System.Text.Encoding.UTF8.GetBytes($"{vault.Uid}|outputs|{p}")).ToString(), SmartContractUID = vault.Uid, TxHex = "",
                            Inputs = new List<string> { new string('f', 64) + ":" + p }, InputSats = outputs * 546L + 1_000, BitcoinHeight = 1, SeenAtVfxHeight = Tip,
                            Outputs = Enumerable.Range(0, outputs).Select(o => new BtcTxOutput { ScriptHex = scripts[o % 2], Sats = 546 }).ToList(),
                        });
                    StateWriteContext.Clear();
                    made.Add((vault.Uid, addresses));
                }
                while ((Tip + 1) % BtcAttestRules.TakeRetryBlocks == 0) await Apply(Tip + 1);
                var txs = Enumerable.Range(0, requests).Select(i => Request(made[i % vaults].Uid, 200_000, 5 + requests - i, made[i % vaults].Addresses[i / vaults % 2])).ToArray();
                await VerifiedXCore.Services.StateSnapshotService.UpdateCycleAsync(Tip);
                var slot = VerifiedXCore.Services.StateSnapshotService.GetSlots().First(x => x.Height == Tip);
                var before = Globals.LastBlock;
                var viewed = KeptPaymentsCache.ViewsVisitedForTests.Outputs;
                await Apply(Tip + 1, txs);
                var (counted, seen) = (BtcWithdrawals.PinBudgetUsedForTests, KeptPaymentsCache.ViewsVisitedForTests.Outputs - viewed);
                var state = StateAsText();
                // Within 16 outputs a unit counted, and one row's views past it on each vault.
                Assert.True(seen <= BtcWithdrawals.OutputsPerUnit * counted + vaults * payments * (outputs / 2), $"{seen:N0} outputs viewed in a block that counted {counted:N0}");
                // The same block from a cold cache: the same count, the same rows.
                var block = AppliedBlocks[^1];
                VerifiedXCore.Utilities.BlockRollbackUtility.WipeChainDerivedState();
                Assert.True(VerifiedXCore.Services.StateSnapshotService.RestoreSlotToLive(slot.SlotId));
                BtcWithdrawals.ForgetNodeMemoryForTests();
                Globals.LastBlock = before;
                Assert.True(await StateData.UpdateTreis(block));
                Globals.LastBlock = block;
                Assert.Equal(counted, BtcWithdrawals.PinBudgetUsedForTests);
                Assert.True(state == StateAsText(), "the block from a cold cache left another state");
            }
            finally { RestoreBudgetHeights(prior); }
        }
    }
}
