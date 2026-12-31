using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Models;
using Xunit;
using BtcTx = NBitcoin.Transaction;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A withdrawal, or an exit's part, settled by the payment of an equal one has its own transaction on other coins, and both can confirm. From
    /// Globals.PaymentsOnOtherCoinsHeight a Bitcoin reorganisation that drops both leaves each paid once, whichever is back first, and one that waits
    /// for the change of a dropped payment is refunded when that payment can no longer confirm, not before.
    /// </summary>
    public partial class BtcAttest12_BridgeExitTests
    {
        private V _asker = null!;

        /// <summary>The rule of these tests from a height, and as it was after them.</summary>
        private sealed class OtherCoinsFrom : IDisposable
        {
            private readonly long _prior = Globals.PaymentsOnOtherCoinsHeight;
            public OtherCoinsFrom(long height) => Globals.PaymentsOnOtherCoinsHeight = height;
            public void Dispose() => Globals.PaymentsOnOtherCoinsHeight = _prior;
        }

        /// <summary>What <see cref="BothPaid"/> leaves.</summary>
        private sealed record TwoPaid(string Vault, NBitcoin.Script Script, string FirstRef, VfxTx Other, BtcTx Firsts, BtcTx Others, List<VfxTx> After, List<BtcTx> Afters, long Before, long Between)
        {
            public VaultWithdrawalRow First => BtcAttestStore.Withdrawal(FirstRef)!;
            public string FirstsTxid => Firsts.GetHash().ToString();
            public string OthersTxid => Others.GetHash().ToString();
        }

        /// <summary>
        /// Two equal ones are signed for and removed by a rewind. The first (a withdrawal, or an exit's part) is mined again and fixed on the same transaction; the other is not back.
        /// The other's payment confirms and settles the first, then the first's own confirms. <see cref="_asker"/> is paid out of the change of that one, and paid again out of the
        /// change of its own payment.
        /// </summary>
        private async Task<TwoPaid> BothPaid(KeyHolders holders, bool exit, Func<Task>? once = null)
        {
            var (vault, lockId, burn) = await AHoldersBurn(keyHolders: Signers);
            _asker = Funded();
            var script = NBitcoin.Script.FromHex(BtcAttestStore.ScriptRowForVault(vault)!.ScriptHex);
            await Deposit(script, 1_000_000);
            await Mine(Transfer(vault, 0.004M));
            await Mine(Transfer(vault, 0.002M, to: _asker));
            var first = exit ? HoldersExit(burn, (lockId, vault, 0.004M)) : Request(vault, 0.004M, feeRate: 9);
            var other = Request(vault, 0.004M, _holder, feeRate: 8);
            VaultWithdrawalRow FirstRow() => exit ? Part(burn, vault) : WithdrawalRow(first, vault);
            VaultPin? firsts = null, others = null;
            await ARestoreRemoves(async () =>
            {
                await Mine(first);
                await Mine(other);
                (firsts, others) = (FirstRow().Pins.Last(), WithdrawalRow(other, vault).Pins.Last());
                if (!exit) holders.SignedFor(vault, first.Hash, firsts);
                holders.SignedFor(vault, other.Hash, others);
            });
            if (exit) holders.Signed(vault, burn, firsts!);
            await holders.Answer();
            if (once != null) await once();
            await Mine(first);
            Assert.Equal(firsts!.Txid, FirstRow().Pins.Single().Txid);
            Assert.Empty(firsts.Inputs.Intersect(others!.Inputs));
            var before = _btc.Tip;
            var paidOther = await SignAndConfirm(others);
            var between = _btc.Tip;
            Assert.Equal((VaultWithdrawalState.Settled, others.Txid), (FirstRow().State, FirstRow().SettledTxid));
            var paid = await SignAndConfirm(firsts);
            await Mine(Request(vault, 0.0005M));                                          // waits on the change of the other's payment
            var (after, afters) = (new List<VfxTx>(), new List<BtcTx>());
            for (var made = firsts.Txid; after.Count < 2; made = afters[^1].GetHash().ToString())
            {
                after.Add(await Mine(Request(vault, 0.001M, _asker)));
                Assert.Equal(new[] { BtcAttestStore.OutpointKey(made, 1) }, WithdrawalRow(after[^1], vault).Pins.Single().Inputs);
                if (after.Count < 2) afters.Add(await SignAndConfirm(WithdrawalRow(after[^1], vault).Pins.Single()));
            }
            Assert.Equal(0M, await Spendable(vault, _asker));
            return new TwoPaid(vault, script, FirstRow().Ref, other, paid, paidOther, after, afters, before, between);
        }

        private static (VaultWithdrawalState, VaultWithdrawalState) StatesOf(TwoPaid t) => (WithdrawalRow(t.After[0], t.Vault).State, WithdrawalRow(t.After[1], t.Vault).State);

        /// <summary>No payment is written down as made for nothing on any withdrawal of the vault.</summary>
        private static void NothingPaidForNothing(string vault) =>
            Assert.All(Enum.GetValues<VaultWithdrawalState>().SelectMany(s => BtcAttestStore.WithdrawalsOf(vault, s)), w => Assert.True((w.UnowedPaymentTxids?.Count ?? 0) == 0, w.Ref));

        [Theory]
        [InlineData(false, "the first's, then the other's")]
        [InlineData(false, "the other's, then the first's")]
        [InlineData(false, "both in one block")]
        [InlineData(true, "the first's, then the other's")]
        [InlineData(true, "the other's, then the first's")]
        [InlineData(true, "both in one block")]
        public async Task PaymentsOfTwoEqualOnes_ConfirmingAgainInAnyOrder_LeaveEachPaidOnceAndCharged(bool exit, string back)
        {
            using var rules = new ExitRules();
            using var node = new Carrying(this);
            using var holders = new KeyHolders(this);
            using var rule = new OtherCoinsFrom(1);
            var t = await BothPaid(holders, exit);
            await Reorganise(t.Before);
            Assert.Equal((VaultWithdrawalState.Pinned, VaultWithdrawalState.Pinned), StatesOf(t));
            foreach (var payments in back switch
            {
                "the first's, then the other's" => new[] { new[] { t.Firsts }, new[] { t.Others } },
                "the other's, then the first's" => new[] { new[] { t.Others }, new[] { t.Firsts } },
                _ => new[] { new[] { t.Others, t.Firsts } },
            }) await Report(_btc.Mine(payments));
            Assert.Equal((VaultWithdrawalState.Pinned, VaultWithdrawalState.Pinned), StatesOf(t));
            await Report(_btc.Mine(t.Afters[0]));
            Assert.Equal((VaultWithdrawalState.Settled, VaultWithdrawalState.Pinned), StatesOf(t));
            await SignAndConfirm(WithdrawalRow(t.After[1], t.Vault).Pins.Single());
            Assert.Equal((VaultWithdrawalState.Settled, VaultWithdrawalState.Settled), StatesOf(t));
            Assert.Equal(0.004M, await Spendable(t.Vault, _holder));                      // paid, and not charged yet

            HeldForLong();
            await TheValidatorsBook();
            Assert.Equal((VaultWithdrawalState.Settled, VaultWithdrawalState.Settled), (t.First.State, WithdrawalRow(t.Other, t.Vault).State));
            Assert.Equal(new[] { t.FirstsTxid, t.OthersTxid }.OrderBy(x => x), new[] { t.First.SettledTxid!, WithdrawalRow(t.Other, t.Vault).SettledTxid! }.OrderBy(x => x));
            Assert.Equal((0M, 0M), (await Spendable(t.Vault, _holder), await Spendable(t.Vault, _asker)));
            NothingPaidForNothing(t.Vault);
            await NothingMoreToBook();
        }

        /// <summary>The other one is back on the chain, on coins of its own, when its payment confirms again after the first's: that settles it, and it is charged once.</summary>
        [Fact]
        public async Task ThePaymentOfOneThatIsBack_ConfirmingAfterTheFirsts_SettlesIt()
        {
            using var rules = new ExitRules();
            using var node = new Carrying(this);
            using var holders = new KeyHolders(this);
            using var rule = new OtherCoinsFrom(1);
            var t = await BothPaid(holders, exit: false);
            await Reorganise(t.Before);
            await Report(_btc.Mine(t.Firsts));
            await Deposit(t.Script, 1_000_000);
            await Mine(t.Other);
            Assert.Equal(0M, await Spendable(t.Vault, _holder));
            await Report(_btc.Mine(t.Others));
            Assert.Equal((t.FirstsTxid, t.OthersTxid), (t.First.SettledTxid, WithdrawalRow(t.Other, t.Vault).SettledTxid));
            Assert.Equal(0M, await Spendable(t.Vault, _holder));
            NothingPaidForNothing(t.Vault);
            await NothingMoreToBook();
        }

        /// <summary>The block of the report decides: one block before the height, each of the two is as it was before the rule.</summary>
        [Theory]
        [InlineData(true, true)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        [InlineData(false, false)]
        public async Task TheRuleHoldsFromTheBlockOfItsHeight(bool theFirstsFirst, bool atTheHeight)
        {
            using var rules = new ExitRules();
            using var node = new Carrying(this);
            using var holders = new KeyHolders(this);
            using var rule = new OtherCoinsFrom(long.MaxValue);
            var t = await BothPaid(holders, exit: false);
            await Reorganise(t.Before);
            if (theFirstsFirst) await Report(_btc.Mine(t.Firsts));
            Globals.PaymentsOnOtherCoinsHeight = Tip + (atTheHeight ? 1 : 2);
            await Report(_btc.Mine(t.Others));
            if (theFirstsFirst)
            {
                Assert.Equal(atTheHeight ? null : new[] { t.OthersTxid }, t.First.UnowedPaymentTxids);
                Assert.Equal(atTheHeight, BtcAttestStore.Payment(t.OthersTxid, t.Vault) is { ClaimedByRef: null, Dropped: false });
            }
            else
            {
                Assert.Equal(atTheHeight ? (VaultWithdrawalState.Pinned, VaultWithdrawalState.Pinned) : (VaultWithdrawalState.Void, VaultWithdrawalState.Void), StatesOf(t));
                Assert.Equal(atTheHeight ? 0M : 0.002M, await Spendable(t.Vault, _asker));
            }
        }

        /// <summary>
        /// The first's own payment is dropped and lost for good: the coin it needs is spent by a later withdrawal. Those that waited for its change, one of them for the change
        /// of the other's payment, are closed then and refunded once each; until then they stay as they are. So it is when the reorganisation leaves the other's payment where it was.
        /// </summary>
        [Theory]
        [InlineData(false, false)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public async Task APaymentLostLater_HasThoseThatWaitForItsChangeRefundedOnce(bool exit, bool theOthersStays)
        {
            using var rules = new ExitRules();
            using var node = new Carrying(this);
            using var holders = new KeyHolders(this);
            using var rule = new OtherCoinsFrom(1);
            var t = await BothPaid(holders, exit);
            await LostLater(t, theOthersStays);
            Assert.Equal((VaultWithdrawalState.Void, VaultWithdrawalState.Void), StatesOf(t));
            Assert.Equal(0.002M, await Spendable(t.Vault, _asker));
            var (first, second) = (WithdrawalRow(t.After[0], t.Vault), WithdrawalRow(t.After[1], t.Vault));

            // More of the vault's coins move, and the retries and closings of many blocks run: nothing is refunded again.
            await Deposit(t.Script, 300_000);
            await SignAndConfirm(WithdrawalRow(await Mine(Request(t.Vault, 0.001M)), t.Vault).Pins.Last());
            for (var block = 0; block < 35; block++) await Apply(Tip + 1);
            Assert.Equal(0.002M, await Spendable(t.Vault, _asker));
            Assert.Equal((first.ClosedAtVfxHeight, second.ClosedAtVfxHeight), (WithdrawalRow(t.After[0], t.Vault).ClosedAtVfxHeight, WithdrawalRow(t.After[1], t.Vault).ClosedAtVfxHeight));
            Assert.Equal((VaultWithdrawalState.Settled, t.OthersTxid), (t.First.State, t.First.SettledTxid));
        }

        /// <summary>The first's payment is dropped, with the other's or alone; then one more request takes the coin it needs, and is paid.</summary>
        private async Task LostLater(TwoPaid t, bool theOthersStays)
        {
            await Reorganise(theOthersStays ? t.Between : t.Before);
            if (!theOthersStays) await Report(_btc.Mine(t.Others));
            Assert.Equal((VaultWithdrawalState.Settled, t.OthersTxid), (t.First.State, t.First.SettledTxid));
            var needs = BtcAttestStore.OutpointKey(t.Firsts.Inputs.Single().PrevOut.Hash.ToString(), t.Firsts.Inputs.Single().PrevOut.N);
            Assert.Equal(VaultCoinStatus.Unspent, BtcAttestStore.Coin(needs)!.Status);
            Assert.Equal((VaultWithdrawalState.Pinned, VaultWithdrawalState.Pinned), StatesOf(t));
            Assert.Equal(0M, await Spendable(t.Vault, _asker));
            for (var taken = false; !taken;)
            {
                var pin = WithdrawalRow(await Mine(Request(t.Vault, 0.001M)), t.Vault).Pins.Single();
                taken = pin.Inputs.Contains(needs);
                Assert.Equal((VaultWithdrawalState.Pinned, VaultWithdrawalState.Pinned), StatesOf(t));
                await SignAndConfirm(pin);
            }
        }

        /// <summary>
        /// An exit's part that waits for the change of a payment lost later is fixed again on other coins once that is buried, as any part whose transaction can never confirm, and is paid once.
        /// </summary>
        [Fact]
        public async Task AnExitsPartThatWaitsForTheChangeOfAPaymentLostLater_IsPaidOnceOnOtherCoins()
        {
            using var rules = new ExitRules();
            using var node = new Carrying(this);
            using var holders = new KeyHolders(this);
            using var rule = new OtherCoinsFrom(1);
            var t = await BothPaid(holders, exit: false);
            // Another exit, out of the change of the second payment the asker got.
            await SignAndConfirm(WithdrawalRow(t.After[1], t.Vault).Pins.Single());
            var change = BtcAttestStore.OutpointKey(WithdrawalRow(t.After[1], t.Vault).SettledTxid!, 1);
            var lockId = await Lock(t.Vault, 0.001M);
            var burn = NewBurn();
            AttestHoldersBurn(burn, 100_000);
            await Mine(HoldersExit(burn, (lockId, t.Vault, 0.001M)));
            Assert.Equal(new[] { change }, Part(burn, t.Vault).Pins.Single().Inputs);

            await LostLater(t, theOthersStays: false);
            Assert.Equal((VaultWithdrawalState.Void, VaultWithdrawalState.Void), StatesOf(t));
            Assert.Equal(VaultWithdrawalState.Waiting, Part(burn, t.Vault).State);
            Assert.True(Part(burn, t.Vault).Pins.Single().Dead);
            await Deposit(t.Script, 1_000_000);
            while (Part(burn, t.Vault).State == VaultWithdrawalState.Waiting) await Report(_btc.Mine());
            await SignAndConfirm(Part(burn, t.Vault).Pins.Last());
            Assert.Equal((VaultWithdrawalState.Settled, 100_000L), (Part(burn, t.Vault).State, Part(burn, t.Vault).AmountSats));
            Assert.True(Record(burn).IsComplete);
            Assert.True(VBTCLockDrawn(lockId));
        }

        private static bool VBTCLockDrawn(string lockId) => VerifiedXCore.Bitcoin.Models.VBTCBridgeLockState.GetByLockId(lockId)!.IsUnlocked;

        /// <summary>
        /// The same blocks applied again, from a snapshot and with restores in between, leave the same state after each, the rule's height among them.
        /// </summary>
        [Theory]
        [InlineData(0)]                                                                   // the height is the block both payments are reported again from
        [InlineData(1)]
        [InlineData(3)]
        public async Task TheBlocksAroundTheHeight_LeaveTheSameState_AppliedAgainAndRestored(int laterBy)
        {
            var prior = SettingsNow();
            try
            {
                using var rules = new ExitRules();
                using var node = new Carrying(this);
                using var holders = new KeyHolders(this);
                using var rule = new OtherCoinsFrom(long.MaxValue);
                var t = await BothPaid(holders, exit: false, once: BeginRecording);
                await Reorganise(t.Before);
                Globals.PaymentsOnOtherCoinsHeight = Tip + 1 + laterBy;
                foreach (var payment in new[] { t.Others, t.Firsts }) await Report(_btc.Mine(payment));
                await Reorganise(t.Before);                                               // once more, the other way round
                foreach (var payment in new[] { t.Firsts, t.Others }) await Report(_btc.Mine(payment));
                var blocks = RecordedBlocks!;
                RecordedBlocks = null;
                async Task<string> Judged() => $"{await Spendable(t.Vault, _asker)} {await Spendable(t.Vault, _holder)} {await Spendable(t.Vault, Minter)}";
                var plain = await ApplyAgain(blocks, RecordedTipBefore, Judged, null);
                var unlike = FirstDifference(blocks, RecordedStates, plain.States);
                Assert.True(unlike == null, $"applied again, the blocks do not leave what they did in the run that made them, at {unlike}");
                foreach (var seed in new[] { 1, 2 })
                {
                    var little = await ApplyAgain(blocks, RecordedTipBefore, Judged, new Random(seed));
                    var found = FirstDifference(blocks, plain.AfterEach, little.AfterEach);
                    Assert.True(found == null, $"the node that knows little differs at {found}\n  its steps: {string.Join("; ", little.Steps)}");
                }
            }
            finally
            {
                RecordedBlocks = null;
                Use(prior);
            }
        }
    }
}
