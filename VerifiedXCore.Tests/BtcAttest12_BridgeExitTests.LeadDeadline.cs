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
        /// <summary>
        /// A pass leads rows for at most its budget, all together: rows that each use their slice held the rows behind them
        /// for as long as there were rows. A run that would outlast what is left of the budget is not begun, and the rows
        /// not led wait for the next pass, which begins with them. Measured on a test clock, so a busy machine cannot move it.
        /// </summary>
        [Fact]
        public async Task APassLeadsRowsForItsBudgetOnly_AndTheNextPassBeginsWithTheRowsItDidNotReach()
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            for (var i = 0; i < 3; i++) await Deposit(vault.Script, 1_000_000);
            var burns = Enumerable.Range(0, 3).Select(_ => NewBurn()).ToList();
            foreach (var burn in burns) await Mine(Exit(burn, BtcDest, (await Lock(vault.Uid, 0.004M), vault.Uid, 0.004M)));
            var pins = burns.Select(b => Assert.Single(Part(b, vault.Uid).Pins)).ToList();
            var tip = pins.Max(p => p.PinnedAtVfxHeight) + 4 * BtcWithdrawalSigner.TurnBlocks;

            var priorBudget = BtcWithdrawalSigner.PassLeadBudget;
            var priorClock = BtcWithdrawalSigner.PassClock;
            var now = new DateTime(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc);
            BtcWithdrawalSigner.PassClock = () => now;
            BtcWithdrawalSigner.PassLeadBudget = TimeSpan.FromSeconds(BtcWithdrawalSigner.LeadSliceSeconds);
            BtcWithdrawalSigner.ForgetResumePoint();
            BtcWithdrawalSigner.ForgetAttempts();
            var taken = new List<string>();
            try
            {
                Assert.Equal(TimeSpan.FromSeconds(90), BtcWithdrawalSigner.LeadDeadline(1));
                BtcWithdrawalSigner.SignedCopyOnBitcoin = _ => Task.FromResult<NBitcoin.Transaction?>(null);
                BtcWithdrawalSigner.SignAndBroadcast = (row, p) =>
                {
                    lock (taken) taken.Add(p.Txid);
                    now += TimeSpan.FromSeconds(120);                       // each run takes 120 s on the pass's clock
                    return Task.FromResult((false, "slow holders"));        // not signed: due again later
                };
                var first = await BtcWithdrawalSigner.TickAsync(Signers[1].Address, tip);
                // 120 s, then 240 s: 60 s are left, under the third row's 90 s, so its run is not begun.
                Assert.Equal(2, first.Count);
                var reached = first.ToHashSet();
                var left = pins.Select(p => p.Txid).Single(t => !reached.Contains(t));

                BtcWithdrawalSigner.ForgetAttempts();                       // as once the rows are due again
                taken.Clear();
                var second = await BtcWithdrawalSigner.TickAsync(Signers[1].Address, tip);
                Assert.Equal(left, second.First());                         // the next pass begins with the row the last did not reach
                Assert.Equal(2, second.Count);
            }
            finally
            {
                BtcWithdrawalSigner.PassLeadBudget = priorBudget;
                BtcWithdrawalSigner.PassClock = priorClock;
                BtcWithdrawalSigner.ForgetResumePoint();
                BtcWithdrawalSigner.ForgetAttempts();
            }
        }

        /// <summary>
        /// Before a row is led, the hosts are asked whether they show its transaction signed. That asking counts toward the
        /// pass's budget: once the budget is spent, the rows after it are not asked about, and the next pass begins with the
        /// first row this one did not reach. Measured on a test clock.
        /// </summary>
        [Fact]
        public async Task AskingTheHostsForASignedCopy_CountsTowardThePassBudget_AndRowsPastItAreNotAskedAbout()
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            for (var i = 0; i < 3; i++) await Deposit(vault.Script, 1_000_000);
            var burns = Enumerable.Range(0, 3).Select(_ => NewBurn()).ToList();
            foreach (var burn in burns) await Mine(Exit(burn, BtcDest, (await Lock(vault.Uid, 0.004M), vault.Uid, 0.004M)));
            var pins = burns.Select(b => Assert.Single(Part(b, vault.Uid).Pins)).ToList();
            var tip = pins.Max(p => p.PinnedAtVfxHeight) + 4 * BtcWithdrawalSigner.TurnBlocks;

            var priorBudget = BtcWithdrawalSigner.PassLeadBudget;
            var priorClock = BtcWithdrawalSigner.PassClock;
            var now = new DateTime(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc);
            BtcWithdrawalSigner.PassClock = () => now;
            BtcWithdrawalSigner.PassLeadBudget = TimeSpan.FromSeconds(BtcWithdrawalSigner.LeadSliceSeconds);
            BtcWithdrawalSigner.ForgetResumePoint();
            BtcWithdrawalSigner.ForgetAttempts();
            var asked = new List<string>();
            var taken = new List<string>();
            var slowHosts = true;
            try
            {
                BtcWithdrawalSigner.SignedCopyOnBitcoin = p =>
                {
                    lock (asked) asked.Add(p.Txid);
                    if (slowHosts) now += TimeSpan.FromSeconds(BtcWithdrawalSigner.LeadSliceSeconds + 10); // the hosts answer slowly
                    return Task.FromResult<NBitcoin.Transaction?>(null);
                };
                BtcWithdrawalSigner.SignAndBroadcast = (row, p) =>
                {
                    lock (taken) taken.Add(p.Txid);
                    return Task.FromResult((false, "slow holders"));
                };

                var first = await BtcWithdrawalSigner.TickAsync(Signers[1].Address, tip);
                // The first asking used the whole budget: nothing is led, and the other two rows are not asked about.
                Assert.Single(asked);
                Assert.Empty(first);
                Assert.Empty(taken);
                var reachedFirst = asked[0];

                // Hosts that answer at once: the next pass begins with the row the last one stopped at, and leads all three.
                slowHosts = false;
                asked.Clear();
                var second = await BtcWithdrawalSigner.TickAsync(Signers[1].Address, tip);
                Assert.Equal(reachedFirst, asked.First());
                Assert.Equal(reachedFirst, second.First());
                Assert.Equal(3, second.Count);
                Assert.Equal(3, asked.Count);
            }
            finally
            {
                BtcWithdrawalSigner.PassLeadBudget = priorBudget;
                BtcWithdrawalSigner.PassClock = priorClock;
                BtcWithdrawalSigner.ForgetResumePoint();
                BtcWithdrawalSigner.ForgetAttempts();
            }
        }

        /// <summary>
        /// Hosts that take the question and never answer it hold the pass for no longer than what is left of its budget; the
        /// row asked about is where the next pass begins.
        /// </summary>
        [Fact]
        public async Task HostsThatNeverAnswer_HoldThePassNoLongerThanItsBudget()
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            for (var i = 0; i < 2; i++) await Deposit(vault.Script, 1_000_000);
            var burns = Enumerable.Range(0, 2).Select(_ => NewBurn()).ToList();
            foreach (var burn in burns) await Mine(Exit(burn, BtcDest, (await Lock(vault.Uid, 0.004M), vault.Uid, 0.004M)));
            var pins = burns.Select(b => Assert.Single(Part(b, vault.Uid).Pins)).ToList();
            var tip = pins.Max(p => p.PinnedAtVfxHeight) + 4 * BtcWithdrawalSigner.TurnBlocks;

            var priorBudget = BtcWithdrawalSigner.PassLeadBudget;
            var priorDeadline = BtcWithdrawalSigner.LeadDeadline;
            BtcWithdrawalSigner.PassLeadBudget = TimeSpan.FromMilliseconds(500);
            BtcWithdrawalSigner.LeadDeadline = _ => TimeSpan.FromMilliseconds(100);
            BtcWithdrawalSigner.ForgetResumePoint();
            BtcWithdrawalSigner.ForgetAttempts();
            var asked = 0;
            var taken = 0;
            try
            {
                BtcWithdrawalSigner.SignedCopyOnBitcoin = _ =>
                {
                    Interlocked.Increment(ref asked);
                    return new TaskCompletionSource<NBitcoin.Transaction?>().Task; // never answers
                };
                BtcWithdrawalSigner.SignAndBroadcast = (row, p) => { Interlocked.Increment(ref taken); return Task.FromResult((true, p.Txid)); };

                var watch = Stopwatch.StartNew();
                var led = await BtcWithdrawalSigner.TickAsync(Signers[1].Address, tip).WaitAsync(TimeSpan.FromSeconds(30));
                watch.Stop();

                Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"the pass took {watch.Elapsed.TotalSeconds:0.0} s");
                Assert.Equal(1, asked);
                Assert.Equal(0, taken);
                Assert.Empty(led);
            }
            finally
            {
                BtcWithdrawalSigner.PassLeadBudget = priorBudget;
                BtcWithdrawalSigner.LeadDeadline = priorDeadline;
                BtcWithdrawalSigner.ForgetResumePoint();
                BtcWithdrawalSigner.ForgetAttempts();
            }
        }

        /// <summary>
        /// Sending a signed copy again waits on the hosts too: hosts that take it and never answer hold the pass for no
        /// longer than what is left of its budget, and the next pass begins by sending that copy again.
        /// </summary>
        [Fact]
        public async Task SendingASignedCopyAgain_CountsTowardThePassBudget_AndIsSentFirstInTheNextPass()
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            for (var i = 0; i < 3; i++) await Deposit(vault.Script, 1_000_000);
            var burns = Enumerable.Range(0, 3).Select(_ => NewBurn()).ToList();
            foreach (var burn in burns) await Mine(Exit(burn, BtcDest, (await Lock(vault.Uid, 0.004M), vault.Uid, 0.004M)));
            var pins = burns.Select(b => Assert.Single(Part(b, vault.Uid).Pins)).ToList();
            var tip = pins.Max(p => p.PinnedAtVfxHeight) + 4 * BtcWithdrawalSigner.TurnBlocks;

            var priorBudget = BtcWithdrawalSigner.PassLeadBudget;
            var priorDeadline = BtcWithdrawalSigner.LeadDeadline;
            var priorSend = BtcWithdrawalSigner.SendAgain;
            BtcWithdrawalSigner.PassLeadBudget = TimeSpan.FromMilliseconds(500);
            BtcWithdrawalSigner.LeadDeadline = _ => TimeSpan.FromMilliseconds(100);
            BtcWithdrawalSigner.ForgetResumePoint();
            BtcWithdrawalSigner.ForgetAttempts();
            BtcWithdrawalSigner.ForgetSignedCopies();
            var copies = new Dictionary<string, NBitcoin.Transaction>();
            var asked = new List<string>();
            var sent = new List<string>();
            var hostsHang = true;
            try
            {
                // Every row is shown signed by a host (a stand-in transaction per row), so none is led.
                BtcWithdrawalSigner.SignedCopyOnBitcoin = p =>
                {
                    lock (asked) asked.Add(p.Txid);
                    var tx = NBitcoin.Network.Main.CreateTransaction();
                    tx.Inputs.Add(new NBitcoin.TxIn(new NBitcoin.OutPoint(NBitcoin.uint256.One, (uint)asked.Count)));
                    tx.Outputs.Add(NBitcoin.Money.Satoshis(1_000), new NBitcoin.Key().PubKey.Hash.ScriptPubKey);
                    lock (copies) copies[tx.GetHash().ToString()] = tx;
                    return Task.FromResult<NBitcoin.Transaction?>(tx);
                };
                BtcWithdrawalSigner.SendAgain = tx =>
                {
                    lock (sent) sent.Add(tx.GetHash().ToString());
                    return hostsHang
                        ? new TaskCompletionSource<(bool, string, string)>().Task           // taken and never answered
                        : Task.FromResult((true, tx.GetHash().ToString(), ""));
                };
                BtcWithdrawalSigner.SignAndBroadcast = (row, p) => throw new InvalidOperationException("no row is led here");

                var watch = Stopwatch.StartNew();
                var first = await BtcWithdrawalSigner.TickAsync(Signers[1].Address, tip).WaitAsync(TimeSpan.FromSeconds(30));
                watch.Stop();
                Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"the pass took {watch.Elapsed.TotalSeconds:0.0} s");
                Assert.Empty(first);
                Assert.Single(asked);
                var stuck = Assert.Single(sent);

                hostsHang = false;
                sent.Clear();
                await BtcWithdrawalSigner.TickAsync(Signers[1].Address, tip);
                Assert.Equal(stuck, sent.First());                                        // the copy not sent is sent first
                Assert.Equal(3, sent.Count);
                Assert.Equal(3, asked.Count);                                             // the held copy is not asked for again
            }
            finally
            {
                BtcWithdrawalSigner.PassLeadBudget = priorBudget;
                BtcWithdrawalSigner.LeadDeadline = priorDeadline;
                BtcWithdrawalSigner.SendAgain = priorSend;
                BtcWithdrawalSigner.ForgetResumePoint();
                BtcWithdrawalSigner.ForgetAttempts();
                BtcWithdrawalSigner.ForgetSignedCopies();
            }
        }

        /// <summary>
        /// The first run of a pass is cut to what is left of the budget, but is not begun with less than one input's time:
        /// with too little left, the row waits for the next pass and is not counted as tried. Measured on a test clock.
        /// </summary>
        [Fact]
        public async Task AFirstRunIsNotBegunWithLessThanOneInputsTimeLeft()
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            for (var i = 0; i < 2; i++) await Deposit(vault.Script, 1_000_000);
            var burns = Enumerable.Range(0, 2).Select(_ => NewBurn()).ToList();
            foreach (var burn in burns) await Mine(Exit(burn, BtcDest, (await Lock(vault.Uid, 0.004M), vault.Uid, 0.004M)));
            var pins = burns.Select(b => Assert.Single(Part(b, vault.Uid).Pins)).ToList();
            var tip = pins.Max(p => p.PinnedAtVfxHeight) + 4 * BtcWithdrawalSigner.TurnBlocks;

            var priorBudget = BtcWithdrawalSigner.PassLeadBudget;
            var priorClock = BtcWithdrawalSigner.PassClock;
            var now = new DateTime(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc);
            BtcWithdrawalSigner.PassClock = () => now;
            BtcWithdrawalSigner.PassLeadBudget = TimeSpan.FromSeconds(BtcWithdrawalSigner.LeadSliceSeconds);
            BtcWithdrawalSigner.ForgetResumePoint();
            BtcWithdrawalSigner.ForgetAttempts();
            var asked = 0;
            var taken = 0;
            try
            {
                Assert.Equal(TimeSpan.FromSeconds(90), BtcWithdrawalSigner.LeadDeadline(1));
                BtcWithdrawalSigner.SignedCopyOnBitcoin = _ =>
                {
                    asked++;
                    now += TimeSpan.FromSeconds(280);                       // 20 s are left after it
                    return Task.FromResult<NBitcoin.Transaction?>(null);
                };
                BtcWithdrawalSigner.SignAndBroadcast = (row, p) => { taken++; return Task.FromResult((false, "slow holders")); };

                var led = await BtcWithdrawalSigner.TickAsync(Signers[1].Address, tip);

                Assert.Empty(led);
                Assert.Equal(0, taken);
                Assert.Equal(1, asked);                                     // nor is the next row asked about
            }
            finally
            {
                BtcWithdrawalSigner.PassLeadBudget = priorBudget;
                BtcWithdrawalSigner.PassClock = priorClock;
                BtcWithdrawalSigner.ForgetResumePoint();
                BtcWithdrawalSigner.ForgetAttempts();
            }
        }
    }
}
