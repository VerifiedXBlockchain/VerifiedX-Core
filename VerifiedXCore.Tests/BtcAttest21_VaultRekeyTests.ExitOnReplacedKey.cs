using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Models;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class BtcAttest21_VaultRekeyTests
    {
        /// <summary>
        /// An exit part fixed on a vault's key before the vault is re-keyed, raised by rule as far as it can be and still not
        /// confirming. No withdrawal can take its coin (a withdrawal spends the current key's coins only), and the sweep did
        /// not take an exit's coin, so the coin paid nobody for as long as that lasted. From ReplacedKeyCoinsHeight the sweep
        /// takes it, at twice the part's rate: when the sweep confirms, the part is void and its coin is the current key's.
        /// </summary>
        [Theory]
        [InlineData(true, 25_186L)]    // its raises stop when the fee would leave too little to pay
        [InlineData(true, 500_000L)]   // raised to the end, past the sweep's own ceiling
        [InlineData(false, 25_186L)]
        public async Task AnExitPartStuckOnAReplacedKey_GivesItsCoinToTheSweep_FromTheHeight(bool fromTheHeight, long partSats)
        {
            var prior = (Globals.ReplacedKeyCoinsHeight, Globals.ExitPartTakeoverHeight, Globals.BridgeIntraBlockGuardHeight, Globals.BridgeVoidKeepsLocksHeight);
            (Globals.ReplacedKeyCoinsHeight, Globals.ExitPartTakeoverHeight) = (fromTheHeight ? 1 : long.MaxValue, 1);
            (Globals.BridgeIntraBlockGuardHeight, Globals.BridgeVoidKeepsLocksHeight) = (1, 1);
            var caster = Signers[0];
            Globals.BootstrapCasterAddresses.Add(caster.Address);
            try
            {
                await Start();
                var vault = await CreateVault(H1 + 1, keyHolders: Signers);
                var deposit = await Deposit(vault.Script, 1_000_000);
                var coin = BtcAttestStore.OutpointKey(deposit.GetHash().ToString(), 0);
                var lockId = Guid.NewGuid().ToString("N");
                await Mine(SignedBy(Minter, Minter.Address, TransactionType.VBTC_V2_BRIDGE_LOCK,
                    new { Function = "VBTCBridgeLock()", ContractUID = vault.Uid, LockId = lockId, Amount = partSats / 100_000_000M, AmountSats = partSats, EvmDestination = "0x" + new string('a', 40) }));
                var burn = "0x" + Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
                var exit = SignedBy(caster, caster.Address, TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC, new
                {
                    Function = "VBTCBridgeExitToBTC()", ContractUID = vault.Uid, LockId = lockId,
                    Amount = partSats / 100_000_000M, AmountSats = partSats, TotalAmount = partSats / 100_000_000M, TotalAmountSats = partSats,
                    BtcDestination = BtcDest, BaseBurnTxHash = burn,
                    Allocations = new List<PoolUnlockAllocation> { new() { LockId = lockId, SmartContractUID = vault.Uid, UnlockAmount = partSats / 100_000_000M } },
                });
                exit.Fee = 0; exit.Build(); exit.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(exit.Hash, caster.Key, caster.Pub);
                await Mine(exit);
                var partRef = BtcWithdrawals.ExitRefOf(VBTCBridgeBtcExitState.GetByBurnHash(burn)!, vault.Uid);
                Assert.Contains(coin, Assert.Single(Part(partRef).Pins).Inputs);

                // The vault is re-keyed; the part's coin stays under the old key, held by the part.
                var stillHere = Signers.Take(3).ToList();
                await ToNextEpoch(stillHere, leaving: Signers.Skip(3));
                await Mine(RekeyTx(vault.Uid, Ceremony(vault.Uid, stillHere, 2, caster.Address).Proof));
                var old = BtcAttestStore.ScriptRowsForVault(vault.Uid)[0];
                Assert.True(old.RetiredAtVfxHeight > 0);

                // Raised by rule as far as it can be, and then unconfirmed for the stuck window.
                long Looks(long from) => from % BtcAttestRules.TakeRetryBlocks == 0 ? from : from + BtcAttestRules.TakeRetryBlocks - from % BtcAttestRules.TakeRetryBlocks;
                for (var seen = -1; Part(partRef).Pins.Count != seen;)
                {
                    seen = Part(partRef).Pins.Count;
                    await AdvanceTo(Looks(Part(partRef).Pins[^1].PinnedAtVfxHeight + BtcAttestRules.StuckPinBlocks));
                }
                var newest = Part(partRef).Pins[^1];
                if (partSats > 100_000) Assert.True(newest.FeeRate > BtcWithdrawals.SweepMaxFeeRate / 2, $"raised to {newest.FeeRate}");
                await AdvanceTo(Looks(newest.PinnedAtVfxHeight + BtcAttestRules.StuckPinBlocks) + BtcAttestRules.TakeRetryBlocks);

                var sweeps = BtcAttestStore.WithdrawalsOf(vault.Uid, VaultWithdrawalState.Pinned).Where(w => w.IsSweep && w.SweepFromScriptHex == old.ScriptHex).ToList();
                if (!fromTheHeight)
                {
                    Assert.Empty(sweeps);                                                 // the coin stays the part's
                    Assert.Equal(VaultWithdrawalState.Pinned, Part(partRef).State);
                    return;
                }
                var sweep = Assert.Single(sweeps);
                var pin = sweep.Pins.Last(p => !p.Dead);
                Assert.Contains(coin, pin.Inputs);
                Assert.True(pin.FeeRate > newest.FeeRate);

                await SignAndConfirm(pin);
                var after = Part(partRef);                                                // void, to be fixed again on the vault's coins
                Assert.True(!after.Pins.Any(p => !p.Dead && p.Inputs.Contains(coin)) && after.State != VaultWithdrawalState.Settled,
                    $"{after.State}: {after.WaitingReason}");
                var current = BtcAttestStore.ScriptRowForVault(vault.Uid)!;
                Assert.Equal(1_000_000 - pin.FeeSats, BtcVaultKeys.HeldUnder(current));    // the coin is the current key's now, less the sweep's fee
            }
            finally
            {
                (Globals.ReplacedKeyCoinsHeight, Globals.ExitPartTakeoverHeight, Globals.BridgeIntraBlockGuardHeight, Globals.BridgeVoidKeepsLocksHeight) = prior;
                Globals.BootstrapCasterAddresses.Remove(caster.Address);
            }
        }
    }
}
