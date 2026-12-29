using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class ProducerBlockRoomTests
    {
        [Theory]
        [InlineData("transfer", true)]
        [InlineData("transfer", false)]
        [InlineData("withdrawal", true)]
        [InlineData("lock", true)]
        [InlineData("shield", true)]
        [InlineData("multi", true)]
        public async Task OnlyTheLiveVaultPositionNeedsAFullCheck(string kind, bool moved)
        {
            var prior = (Globals.VaultMinimumPositionHeight, Globals.VaultLedgerHeight, Globals.WithdrawalEscrowHeight, Globals.V2TransferMultiHeight);
            try
            {
                await Start();
                ClockStandsStill();
                Globals.VaultMinimumPositionHeight = Globals.WithdrawalEscrowHeight = Globals.V2TransferMultiHeight = Tip + 1;
                Globals.VaultLedgerHeight = moved ? 1 : long.MaxValue;
                var holders = Enumerable.Range(0, 13).Select(_ => Funded()).ToList();
                var vaults = Enumerable.Range(0, kind == "multi" ? 2 : 1).Select(i => TokenUid(3000 + i)).ToList();
                var owner = Funded();
                foreach (var uid in vaults)
                {
                    SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
                    {
                        SmartContractUID = uid, OwnerAddress = owner.Address, ContractData = VbtcTestContracts.VbtcV2ContractData,
                        SCStateTreiTokenizationTXes = holders.Select(h => new SmartContractStateTreiTokenizationTX
                            { FromAddress = "+", ToAddress = h.Address, Amount = 0.0011M }).ToList()
                    });
                    BtcAttestStore.SaveScript(new VaultDepositScriptRow
                    {
                        ScriptHex = Guid.NewGuid().ToString("N"), SmartContractUID = uid, KeyUID = uid, CreatedAtVfxHeight = Tip,
                        Holders = holders.Select(h => h.Address).ToList(), HealthyHolders = holders.Count, MinSigners = 9
                    });
                }
                Transaction Send(Key from, decimal amount, int i)
                {
                    if (kind == "shield") return VbtcShield(from, vaults[0], amount, Tip + 1);
                    var to = kind is "transfer" or "multi" ? AKey().Address : from.Address;
                    var data = kind switch
                    {
                        "withdrawal" => JsonConvert.SerializeObject(new { Function = "VBTCWithdrawalRequest()", ContractUID = vaults[0],
                            BTCAddress = "bc1qw508d6qejxtdg4y5r3zarvary0c5xw7kv8f3t4", Amount = amount, FeeRate = 10, UniqueId = Guid.NewGuid().ToString("N") }),
                        "lock" => JsonConvert.SerializeObject(new { Function = "VBTCBridgeLock()", ContractUID = vaults[0], LockId = Guid.NewGuid().ToString("N"),
                            Amount = amount, AmountSats = (long)(amount * 100_000_000M), EvmDestination = "0x" + new string('1', 40) }),
                        "multi" => VBTCService.BuildMultiTransferTxData(from.Address, to, amount * vaults.Count,
                            vaults.Select(uid => new VBTCV2MultiTransferInput { SCUID = uid, Amount = amount }).ToList()),
                        _ => JsonConvert.SerializeObject(new { Function = "TransferVBTCV2()", ContractUID = vaults[0], FromAddress = from.Address, ToAddress = to, Amount = amount })
                    };
                    return Sign(new Transaction
                    {
                        FromAddress = from.Address, ToAddress = to, Amount = 0.0M, Data = data,
                        TransactionType = kind == "lock" ? TransactionType.VBTC_V2_BRIDGE_LOCK : kind == "withdrawal"
                            ? TransactionType.VBTC_V2_WITHDRAWAL_REQUEST : TransactionType.VBTC_V2_TRANSFER
                    }, from, Now - holders.Count + i);
                }
                var rows = holders.Select((from, i) => Send(from, 0.001M, i)).ToList();
                await PoolWhileLive(rows);
                // Half a minimum less now remains on the last vault for each of the other holders.
                var last = SmartContractStateTrei.GetSmartContractState(vaults[^1])!;
                foreach (var h in holders.Where(h => h != holders[6]))
                    last.SCStateTreiTokenizationTXes!.Add(new SmartContractStateTreiTokenizationTX { FromAddress = h.Address, ToAddress = "-", Amount = -0.00005M });
                SmartContractStateTrei.UpdateSmartContract(last);
                if (moved) Assert.Equal(vaults.Count, VaultLedgerStore.MoveAll(Tip));
                var check = new ProposalPrecheck(Tip + 1, rows);
                foreach (var tx in rows)
                {
                    var guard = SameBlockDebitGuard.TryRegister(tx, new SameBlockDebitGuard.State { BlockHeight = Tip + 1 });
                    Assert.Equal(tx == rows[6], guard.Ok);
                    if (!guard.Ok) Assert.StartsWith(SameBlockDebitGuard.MinimumPositionPrefix, guard.Reason);
                    Assert.Equal(guard.Ok, check.DeadReason(tx) == null);
                }
                // The live holder can also empty its position. An earlier debit in the proposed block changes neither answer.
                var all = Send(holders[6], 0.0011M, 6);
                Assert.True(SameBlockDebitGuard.TryRegister(all, new SameBlockDebitGuard.State { BlockHeight = Tip + 1 }).Ok);
                Assert.Null(check.DeadReason(all));
                if (kind == "transfer")
                {
                    var block = new SameBlockDebitGuard.State { BlockHeight = Tip + 1 };
                    var first = Send(holders[6], 0.00015M, 6);
                    var second = Send(holders[6], 0.0009M, 6);
                    Assert.True(SameBlockDebitGuard.TryRegister(first, block).Ok);
                    Assert.False(SameBlockDebitGuard.TryRegister(second, block).Ok);
                    Assert.Null(check.DeadReason(second));
                    var small = Send(owner, 0.00005M, 6);
                    Assert.NotNull(check.DeadReason(small));
                }
                var seen = new List<string>();
                TransactionData.FullCheckingForTests = tx => seen.Add(tx.Hash);
                var chosen = await Proposed();
                Assert.Equal(new[] { rows[6].Hash }, seen);
                Assert.Contains(chosen, t => t.Hash == rows[6].Hash);
                Assert.All(rows.Where(tx => tx != rows[6]), tx => Assert.False(InPool(tx)));
            }
            finally
            {
                (Globals.VaultMinimumPositionHeight, Globals.VaultLedgerHeight, Globals.WithdrawalEscrowHeight, Globals.V2TransferMultiHeight) = prior;
                RestoreLanes();
            }
        }
    }
}
