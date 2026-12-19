using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A key holder leads the pinned transactions one after another, and waited for each one's signing however long it
    /// took: a run that did not end kept every row after it from being led. A run now has a deadline that grows with
    /// its inputs, the ceremony it is waiting in sees it, and the loop goes on to the next row. Through
    /// BtcWithdrawalSigner.TickAsync.
    /// </summary>
    public partial class BtcAttest12_BridgeExitTests
    {
        [Fact]
        public async Task ASigningRunThatDoesNotEnd_IsGivenUpAtItsDeadline_AndTheRowAfterItIsLed()
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            await Deposit(vault.Script, 1_000_000);
            await Deposit(vault.Script, 1_000_000);
            var first = NewBurn();
            var second = NewBurn();
            await Mine(Exit(first, BtcDest, (await Lock(vault.Uid, 0.004M), vault.Uid, 0.004M)));
            await Mine(Exit(second, BtcDest, (await Lock(vault.Uid, 0.004M), vault.Uid, 0.004M)));
            var pinA = Assert.Single(Part(first, vault.Uid).Pins);
            var pinB = Assert.Single(Part(second, vault.Uid).Pins);

            // A deadline that grows with the inputs, up to one slice: the inputs a run signed are kept, so a transaction of
            // many inputs is signed over several slices, and no run holds the rows after it for longer than one.
            Assert.Equal(TimeSpan.FromSeconds(90), BtcWithdrawalSigner.LeadDeadline(1));
            Assert.Equal(TimeSpan.FromSeconds(300), BtcWithdrawalSigner.LeadDeadline(8));
            Assert.Equal(TimeSpan.FromSeconds(BtcWithdrawalSigner.LeadSliceSeconds), BtcWithdrawalSigner.LeadDeadline(50));

            var priorDeadline = BtcWithdrawalSigner.LeadDeadline;
            BtcWithdrawalSigner.LeadDeadline = inputs => TimeSpan.FromMilliseconds(400 * inputs);
            var ceremonySawTheDeadline = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var taken = new List<string>();
            try
            {
                BtcWithdrawalSigner.SignedCopyOnBitcoin = _ => Task.FromResult<NBitcoin.Transaction?>(null);
                BtcWithdrawalSigner.SignAndBroadcast = async (row, p) =>
                {
                    taken.Add(p.Txid);
                    if (taken.Count == 1)
                    {
                        // The first row's run never ends by itself. What it waits in is given the run's deadline.
                        var deadline = FrostMPCService.RunDeadline.Value;
                        Assert.True(deadline.CanBeCanceled, "the run was given no deadline");
                        try { await Task.Delay(Timeout.Infinite, deadline); }
                        catch (OperationCanceledException) { ceremonySawTheDeadline.TrySetResult(true); throw; }
                    }
                    return (true, p.Txid);
                };

                var watch = Stopwatch.StartNew();
                var led = await BtcWithdrawalSigner.TickAsync(Signers[1].Address, Math.Max(pinA.PinnedAtVfxHeight, pinB.PinnedAtVfxHeight) + 4 * BtcWithdrawalSigner.TurnBlocks);
                watch.Stop();

                Assert.True(watch.Elapsed < TimeSpan.FromSeconds(30), $"the pass took {watch.Elapsed.TotalSeconds:0.0} s");
                Assert.Equal(new[] { pinA.Txid, pinB.Txid }.OrderBy(t => t), taken.OrderBy(t => t)); // the row after it was led
                Assert.Equal(2, led.Count);
                Assert.True(await ceremonySawTheDeadline.Task.WaitAsync(TimeSpan.FromSeconds(10)));
                Assert.False(FrostMPCService.RunDeadline.Value.CanBeCanceled);                       // and no deadline is left behind for what runs next
            }
            finally { BtcWithdrawalSigner.LeadDeadline = priorDeadline; }
        }
    }
}
