using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Models;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A pinned row whose cancel is taken (an exit part fixed in the block its holder's cancel was taken in; the flag is written here
    /// directly, as no history reaches that shape): the signer passes over it, and no signer may sign it. With the flag gone it is led
    /// and may be signed again.
    /// </summary>
    public partial class BtcAttest10_PinnedSigningTests
    {
        [Fact]
        public async Task APinnedRowWhoseCancelIsTaken_IsNotLedNorMaySignersSignIt_TillTheCancelIsSpent()
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            await Report(_btc.Mine(Pay(vault.Script, 150_000)));
            var request = await Request(vault.Uid, 0.001M);
            var row = BtcAttestStore.Withdrawal(BtcWithdrawals.RefOf(request.Hash, vault.Uid))!;
            Assert.Equal(VaultWithdrawalState.Pinned, row.State);
            var pin = row.Pins[0];
            var addresses = Signers.Select(s => s.Address).ToList();
            var me = addresses.OrderBy(a => BtcWithdrawalSigner.Turn(pin.Txid, a, addresses)).First();
            var (priorValidator, priorSynced) = (Globals.ValidatorAddress, Globals.IsChainSynced);
            Globals.ValidatorAddress = me;
            Globals.IsChainSynced = true;
            BtcWithdrawalSigner.SignAndBroadcast = _realSign;
            BtcWithdrawalSigner.SignedCopyOnBitcoin = _ => Task.FromResult<NBitcoin.Transaction?>(null);
            BtcWithdrawalSigner.Reachable = list => Task.FromResult(list);
            foreach (var s in Signers)
                Globals.NetworkValidators[s.Address] = new NetworkValidator { Address = s.Address, IPAddress = "10.0.0.1", PublicKey = s.Pub };
            var ceremonies = 0;
            BtcWithdrawalSigner.CeremonyForTests = (signers, threshold) =>
            {
                ceremonies++;
                return Task.FromResult((false, "", "", "test", (FrostCeremonyOutcome?)FrostCeremonyOutcome.Fail(FrostCeremonyFailureCode.Round2SharesWithheld, "s", "test")));
            };
            try
            {
                async Task Tick() { BtcWithdrawalSigner.ForgetAttempts(); await BtcWithdrawalSigner.TickAsync(me, pin.PinnedAtVfxHeight + BtcWithdrawalSigner.SettleBlocks + 100); }
                var taken = BtcAttestStore.Withdrawal(row.Ref)!;
                taken.CancelRequestedAtVfxHeight = Tip;
                BtcAttestStore.SaveWithdrawal(taken);
                await Tick();
                Assert.Equal(0, ceremonies); // passed over
                Assert.Contains("cancel is taken", BtcWithdrawals.MaySign(request.Hash, vault.Uid, pin.Txid).Reason);

                taken.CancelRequestedAtVfxHeight = null;
                BtcAttestStore.SaveWithdrawal(taken);
                await Tick();
                Assert.Equal(1, ceremonies); // led
                Assert.DoesNotContain("cancel is taken", BtcWithdrawals.MaySign(request.Hash, vault.Uid, pin.Txid).Reason);
            }
            finally
            {
                (Globals.ValidatorAddress, Globals.IsChainSynced) = (priorValidator, priorSynced);
                foreach (var s in Signers) Globals.NetworkValidators.TryRemove(s.Address, out _);
            }
        }
    }
}
