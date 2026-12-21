using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Models;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class BtcAttest10_PinnedSigningTests
    {
        /// <summary>
        /// A holder a run found late on two inputs is named with the run's failure, and the leader's next run of the
        /// transaction leaves it out while the rest meet the key's threshold, as it does a holder that withheld its share.
        /// </summary>
        [Fact]
        public async Task AHolderARunFoundLate_IsLeftOutOfTheNextRun_WhileTheRestMeetTheThreshold()
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            await Report(_btc.Mine(Pay(vault.Script, 150_000)));
            var request = await Request(vault.Uid, 0.001M);
            var pin = BtcAttestStore.Withdrawal(BtcWithdrawals.RefOf(request.Hash, vault.Uid))!.Pins[0];
            var addresses = Signers.Select(s => s.Address).ToList();
            var order = addresses.OrderBy(a => BtcWithdrawalSigner.Turn(pin.Txid, a, addresses)).ToList();
            var me = order[0];
            var lateOne = order[1];
            var asked = new List<string[]>();
            var priorValidator = Globals.ValidatorAddress;
            var priorSynced = Globals.IsChainSynced;
            Globals.ValidatorAddress = me;
            Globals.IsChainSynced = true;
            BtcWithdrawalSigner.SignAndBroadcast = _realSign;
            BtcWithdrawalSigner.SignedCopyOnBitcoin = _ => Task.FromResult<NBitcoin.Transaction?>(null);
            BtcWithdrawalSigner.Reachable = list => Task.FromResult(list);
            foreach (var s in Signers)
                Globals.NetworkValidators[s.Address] = new NetworkValidator { Address = s.Address, IPAddress = "10.0.0.1", PublicKey = s.Pub };
            BtcWithdrawalSigner.CeremonyForTests = (signers, threshold) =>
            {
                asked.Add(signers.Select(v => v.ValidatorAddress).OrderBy(a => a, StringComparer.Ordinal).ToArray());
                var outcome = FrostCeremonyOutcome.Fail(FrostCeremonyFailureCode.Round1InsufficientNonces, "s", "too few");
                outcome.LateHolders = new List<string> { lateOne };
                return Task.FromResult((false, "", "", "too few", (FrostCeremonyOutcome?)outcome));
            };
            try
            {
                async Task Tick() { BtcWithdrawalSigner.ForgetAttempts(); await BtcWithdrawalSigner.TickAsync(me, pin.PinnedAtVfxHeight); }
                await Tick();
                Assert.Contains(lateOne, asked[0]);
                await Tick();
                Assert.DoesNotContain(lateOne, asked[1]);
                Assert.Contains(me, asked[1]);
            }
            finally
            {
                Globals.ValidatorAddress = priorValidator;
                Globals.IsChainSynced = priorSynced;
                foreach (var s in Signers) Globals.NetworkValidators.TryRemove(s.Address, out _);
            }
        }
    }
}
