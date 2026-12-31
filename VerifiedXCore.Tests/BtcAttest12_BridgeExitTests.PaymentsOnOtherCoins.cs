using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.FROST;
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

        /// <summary>The rules that are on before that one, from the first block.</summary>
        private sealed class RulesOfTheDevnet : IDisposable
        {
            private readonly (long, long) _prior = (Globals.WithdrawalWorkInTurnsHeight, Globals.WithdrawalMatchBudgetHeight);
            private readonly ExitRules _exits = new();
            private readonly Action _back = MarigoldExitRulesFromOne();
            public RulesOfTheDevnet() => (Globals.WithdrawalWorkInTurnsHeight, Globals.WithdrawalMatchBudgetHeight) = (1, 1);
            public void Dispose()
            {
                _back();
                _exits.Dispose();
                (Globals.WithdrawalWorkInTurnsHeight, Globals.WithdrawalMatchBudgetHeight) = _prior;
            }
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
            using var rules = new RulesOfTheDevnet();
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
            using var rules = new RulesOfTheDevnet();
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
            using var rules = new RulesOfTheDevnet();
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
        /// of the other's payment, are held then, and refunded once each after that wait; until then they stay as they are. So it is when the reorganisation leaves the other's payment where it was.
        /// </summary>
        [Theory]
        [InlineData(false, false)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public async Task APaymentLostLater_HasThoseThatWaitForItsChangeRefundedOnce(bool exit, bool theOthersStays)
        {
            using var rules = new RulesOfTheDevnet();
            using var node = new Carrying(this);
            using var holders = new KeyHolders(this);
            using var rule = new OtherCoinsFrom(1);
            var t = await BothPaid(holders, exit);
            await LostLater(t, theOthersStays);
            Assert.Equal((VaultWithdrawalState.Held, VaultWithdrawalState.Held), StatesOf(t));
            Assert.Equal(0M, await Spendable(t.Vault, _asker));
            Assert.Empty(BtcAttestStore.OrphanedCoinsHeld());                              // and is not looked at again
            await AdvanceTo(WithdrawalRow(t.After[0], t.Vault).HeldUntilVfxHeight!.Value);
            Assert.Equal((VaultWithdrawalState.Held, VaultWithdrawalState.Held), StatesOf(t));
            await Apply(Tip + 1);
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
            using var rules = new RulesOfTheDevnet();
            using var node = new Carrying(this);
            using var holders = new KeyHolders(this);
            using var rule = new OtherCoinsFrom(1);
            var t = await BothPaid(holders, exit: false);
            var (burn, lockId, _) = await AnExitOutOfTheirChange(t);
            await LostLater(t, theOthersStays: false);
            Assert.Equal((VaultWithdrawalState.Held, VaultWithdrawalState.Held), StatesOf(t));
            Assert.Equal(VaultWithdrawalState.Waiting, Part(burn, t.Vault).State);
            Assert.True(Part(burn, t.Vault).Pins.Single().Dead);
            await Deposit(t.Script, 1_000_000);
            while (Part(burn, t.Vault).State == VaultWithdrawalState.Waiting) await Report(_btc.Mine());
            await SignAndConfirm(Part(burn, t.Vault).Pins.Last());
            Assert.Equal((VaultWithdrawalState.Settled, 100_000L), (Part(burn, t.Vault).State, Part(burn, t.Vault).AmountSats));
            Assert.True(Record(burn).IsComplete);
            Assert.True(VBTCLockDrawn(lockId));
        }

        /// <summary>Another exit, out of the change of the second payment the asker got, which confirms.</summary>
        private async Task<(string Burn, string LockId, BtcTx Second)> AnExitOutOfTheirChange(TwoPaid t)
        {
            var second = await SignAndConfirm(WithdrawalRow(t.After[1], t.Vault).Pins.Single());
            var lockId = await Lock(t.Vault, 0.001M);
            var burn = NewBurn();
            AttestHoldersBurn(burn, 100_000);
            await Mine(HoldersExit(burn, (lockId, t.Vault, 0.001M)));
            Assert.Equal(new[] { BtcAttestStore.OutpointKey(second.GetHash().ToString(), 1) }, Part(burn, t.Vault).Pins.Single().Inputs);
            return (burn, lockId, second);
        }

        /// <summary>
        /// Bitcoin drops what took the coin as well. Those that waited for the change, withdrawals and an exit's part, are fixed on their own transactions again: none is refunded
        /// or fixed on other coins however long that takes, and each is paid once, by its own.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ALossThatBitcoinDropsAsWell_LeavesThoseThatWaitedToBePaidByTheirOwn(bool theOthersStays)
        {
            var prior = SettingsNow();
            try
            {
                using var rules = new RulesOfTheDevnet();
                using var node = new Carrying(this);
                using var holders = new KeyHolders(this);
                using var rule = new OtherCoinsFrom(1);
                var t = await BothPaid(holders, exit: false);
                var (burn, lockId, second) = await AnExitOutOfTheirChange(t);
                VaultWithdrawalRow[] Rows() => new[] { WithdrawalRow(t.After[0], t.Vault), WithdrawalRow(t.After[1], t.Vault), Part(burn, t.Vault) };
                var own = Rows().Select(r => r.Pins.Single()).ToList();
                void AreFixedOnTheirOwn() => Assert.All(Rows().Zip(own), p => Assert.Equal((VaultWithdrawalState.Pinned, p.Second.Txid, false), (p.First.State, p.First.Pins.Single().Txid, p.First.Pins.Single().Dead)));
                BeginRecording();
                await LostLater(t, theOthersStays);
                Assert.Equal(new[] { VaultWithdrawalState.Held, VaultWithdrawalState.Held, VaultWithdrawalState.Waiting }, Rows().Select(r => r.State));

                await Reorganise(theOthersStays ? t.Between : t.Before);
                AreFixedOnTheirOwn();
                Assert.All(Rows(), r => Assert.Equal(new[] { r.Ref }, BtcWithdrawals.RefsOn(BtcAttestStore.Coin(r.Pins.Single().Inputs.Single())!)));
                await LeaveTheSameState(async () => $"{await Spendable(t.Vault, _asker)} {await Spendable(t.Vault, Minter)}");
                _btc.MineEmpty(BtcAttestRules.ExitReopenBurialBlocks + 1);
                await Deposit(t.Script, 1_000_000);
                await AdvanceTo(Tip + BtcAttestRules.HeldForBookingBlocks + 1);
                AreFixedOnTheirOwn();

                foreach (var payment in new[] { t.Others, t.Firsts, t.Afters[0], second }.Skip(theOthersStays ? 1 : 0)) await Report(_btc.Mine(payment));
                await SignAndConfirm(own[2]);
                Assert.All(Rows().Zip(own), p => Assert.Equal((VaultWithdrawalState.Settled, p.Second.Txid), (p.First.State, p.First.SettledTxid)));
                Assert.Equal((0M, true, true), (await Spendable(t.Vault, _asker), Record(burn).IsComplete, VBTCLockDrawn(lockId)));
                NothingPaidForNothing(t.Vault);
            }
            finally
            {
                RecordedBlocks = null;
                Use(prior);
            }
        }

        /// <summary>
        /// Bitcoin drops the coin of an exit's part together with the spend that took it. The part's transaction can confirm again, with the coin's own: the part is not fixed on other coins.
        /// </summary>
        [Fact]
        public async Task APartWhoseCoinIsDroppedWithItsSpend_IsPaidOnceByItsOwn()
        {
            using var rules = new RulesOfTheDevnet();
            using var rule = new OtherCoinsFrom(1);
            var (vault, lockId, burn) = await AHoldersBurn();
            var script = NBitcoin.Script.FromHex(BtcAttestStore.ScriptRowForVault(vault)!.ScriptHex);
            var before = _btc.Tip;
            await Mine(Request(vault, 0.001M));                                           // holds the coin that is there
            var made = await Deposit(script, 900_000);
            await Mine(HoldersExit(burn, (lockId, vault, 0.004M)));
            var own = Part(burn, vault).Pins.Single();
            Assert.Equal(new[] { BtcAttestStore.OutpointKey(made.GetHash().ToString(), 0) }, own.Inputs);
            await Report(_btc.Mine(Pay(new[] { new NBitcoin.OutPoint(made, 0) }, (Elsewhere(), 890_000))));
            Assert.Equal(VaultWithdrawalState.Waiting, Part(burn, vault).State);

            await Reorganise(before);
            _btc.MineEmpty(BtcAttestRules.ExitReopenBurialBlocks + 1);
            await Deposit(script, 1_000_000);
            for (var block = 0; block < 35; block++) await Apply(Tip + 1);
            Assert.Equal((VaultWithdrawalState.Pinned, own.Txid, false), (Part(burn, vault).State, Part(burn, vault).Pins.Single().Txid, Part(burn, vault).Pins.Single().Dead));
            await Report(_btc.Mine(made));
            await SignAndConfirm(own);
            Assert.Equal((VaultWithdrawalState.Settled, true, 400_000L), (Part(burn, vault).State, Record(burn).IsComplete, BtcAttestStore.Total(vault).SettledExitSats));
            NothingPaidForNothing(vault);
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
                using var rules = new RulesOfTheDevnet();
                using var node = new Carrying(this);
                using var holders = new KeyHolders(this);
                using var rule = new OtherCoinsFrom(long.MaxValue);
                var t = await BothPaid(holders, exit: false, once: BeginRecording);
                await Reorganise(t.Before);
                Globals.PaymentsOnOtherCoinsHeight = Tip + 1 + laterBy;
                foreach (var payment in new[] { t.Others, t.Firsts }) await Report(_btc.Mine(payment));
                await Reorganise(t.Before);                                               // once more, the other way round
                foreach (var payment in new[] { t.Firsts, t.Others }) await Report(_btc.Mine(payment));
                await LeaveTheSameState(async () => $"{await Spendable(t.Vault, _asker)} {await Spendable(t.Vault, _holder)} {await Spendable(t.Vault, Minter)}");
            }
            finally
            {
                RecordedBlocks = null;
                Use(prior);
            }
        }

        /// <summary>The recorded blocks applied again from where they began, plainly and on a node that restarts, restores and keeps little: the same state after each.</summary>
        private async Task LeaveTheSameState(Func<Task<string>> judged)
        {
            var blocks = RecordedBlocks!;
            RecordedBlocks = null;
            var plain = await ApplyAgain(blocks, RecordedTipBefore, judged, null);
            var unlike = FirstDifference(blocks, RecordedStates, plain.States);
            Assert.True(unlike == null, $"applied again, the blocks do not leave what they did in the run that made them, at {unlike}");
            foreach (var seed in new[] { 1, 2 })
            {
                var little = await ApplyAgain(blocks, RecordedTipBefore, judged, new Random(seed));
                var found = FirstDifference(blocks, plain.AfterEach, little.AfterEach);
                Assert.True(found == null, $"the node that knows little differs at {found}\n  its steps: {string.Join("; ", little.Steps)}");
            }
        }

        private VfxTx AtRate(string function, VfxTx request, string vault, long rate, V from) => SignedBy(from, from.Address, TransactionType.VBTC_V2_COIN_PIN,
            new { Function = function, ContractUID = vault, WithdrawalRequestHash = request.Hash, FeeRate = rate });

        /// <summary>Two equal ones of two requesters, signed for on two coins and removed by a rewind; neither is back.</summary>
        private async Task<(string Vault, VfxTx One, VfxTx Two, VaultPin Ones, VaultPin Twos)> TwoRemoved(KeyHolders holders)
        {
            var (vault, _, _) = await AHoldersBurn(keyHolders: Signers);
            _asker = Funded();
            var script = NBitcoin.Script.FromHex(BtcAttestStore.ScriptRowForVault(vault)!.ScriptHex);
            await Deposit(script, 1_000_000);
            await Mine(Transfer(vault, 0.004M));
            await Mine(Transfer(vault, 0.004M, to: _asker));
            var (one, two) = (Request(vault, 0.004M, _asker, feeRate: 8), Request(vault, 0.004M, _holder, feeRate: 8));
            VaultPin? ones = null, twos = null;
            await ARestoreRemoves(async () =>
            {
                await Mine(one);
                await Mine(two);
                (ones, twos) = (WithdrawalRow(one, vault).Pins.Last(), WithdrawalRow(two, vault).Pins.Last());
                holders.SignedFor(vault, one.Hash, ones);
                holders.SignedFor(vault, two.Hash, twos);
            });
            await holders.Answer();
            return (vault, one, two, ones!, twos!);
        }

        /// <summary>
        /// The payment of one confirms before either is back, and one that comes back claims it: that one, or the equal one. Bitcoin drops it, the other payment settles the
        /// claimant, and the first confirms again: it is free for whom it was signed for, or whom the other was, and both are charged.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AClaimedPayment_ConfirmingAgainAfterAnotherSettledItsClaimant_IsFreeToBeBooked(bool byWhomItWasSignedFor)
        {
            var prior = SettingsNow();
            try
            {
                using var rules = new RulesOfTheDevnet();
                using var node = new Carrying(this);
                using var holders = new KeyHolders(this);
                using var rule = new OtherCoinsFrom(1);
                var (vault, one, two, ones, twos) = await TwoRemoved(holders);
                BeginRecording();
                var before = _btc.Tip;
                var paidTwo = await SignAndConfirm(twos);
                var claimant = byWhomItWasSignedFor ? two : one;
                await Mine(claimant);
                Assert.Equal((twos.Txid, WithdrawalRow(claimant, vault).Ref), (WithdrawalRow(claimant, vault).SettledTxid, BtcAttestStore.Payment(twos.Txid, vault)!.ClaimedByRef));
                await Reorganise(before);
                await SignAndConfirm(ones);
                Assert.Equal(ones.Txid, WithdrawalRow(claimant, vault).SettledTxid);
                await Report(_btc.Mine(paidTwo));
                HeldForLong();
                await TheValidatorsBook();
                Assert.Equal((VaultWithdrawalState.Settled, VaultWithdrawalState.Settled), (WithdrawalRow(one, vault).State, WithdrawalRow(two, vault).State));
                Assert.Equal((0M, 0M), (await Spendable(vault, _asker), await Spendable(vault, _holder)));
                NothingPaidForNothing(vault);
                await LeaveTheSameState(async () => $"{await Spendable(vault, _asker)} {await Spendable(vault, _holder)}");
            }
            finally
            {
                RecordedBlocks = null;
                Use(prior);
            }
        }

        /// <summary>
        /// What spends the coin that a dropped payment needs may be the payment of the withdrawal that waits for its change, signed on the chain left behind at a fee this
        /// one knows no raise for. Like one whose own coin is taken so, it is held for its key holders' word, and booked; not refunded and paid. When Bitcoin
        /// drops that payment too, both are fixed again as they were, and paid by their own transactions, however late.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task OneWhoseOwnPaymentTakesTheCoinItsCoinRestsOn_IsHeldForItsBooking(bool droppedAsWell)
        {
            var prior = SettingsNow();
            try
            {
                using var rules = new RulesOfTheDevnet();
                using var node = new Carrying(this);
                using var holders = new KeyHolders(this);
                using var rule = new OtherCoinsFrom(1);
                var (vault, _, _) = await AHoldersBurn(keyHolders: Signers);
                _asker = Funded();
                await Mine(Transfer(vault, 0.002M, to: _asker));
                var (first, waits) = (Request(vault, 0.003M, feeRate: 9), Request(vault, 0.002M, _asker, feeRate: 8));
                var raise = AtRate(BtcWithdrawals.FeeBumpFunction, waits, vault, 30, _asker);
                VaultPin? signed = null;
                await ARestoreRemoves(async () =>
                {
                    await Mine(waits);
                    await Mine(raise);
                    holders.SignedFor(vault, waits.Hash, signed = WithdrawalRow(waits, vault).Pins.Last());
                });
                await holders.Answer();
                BeginRecording();
                await Mine(first);
                var before = _btc.Tip;
                Assert.Equal(signed!.Inputs, WithdrawalRow(first, vault).Pins.Single().Inputs);
                var paid = await SignAndConfirm(WithdrawalRow(first, vault).Pins.Single());
                await Mine(waits);
                var change = BtcAttestStore.OutpointKey(paid.GetHash().ToString(), 1);
                Assert.Equal(new[] { change }, WithdrawalRow(waits, vault).Pins.Single().Inputs);
                (VaultWithdrawalState, VaultWithdrawalState) States() => (WithdrawalRow(first, vault).State, WithdrawalRow(waits, vault).State);
                await Reorganise(before);
                await SignAndConfirm(signed);
                Assert.Equal((VaultWithdrawalState.Held, VaultWithdrawalState.Held), States());
                Assert.Equal(0M, await Spendable(vault, _asker));
                Assert.Empty(BtcAttestStore.OrphanedCoinsHeld());                          // and is not looked at again
                if (droppedAsWell)
                {
                    await Reorganise(before);
                    Assert.Equal((VaultWithdrawalState.Pinned, VaultWithdrawalState.Pinned), States());
                    Assert.Equal(new[] { WithdrawalRow(waits, vault).Ref }, BtcWithdrawals.RefsOn(BtcAttestStore.Coin(change)!));
                    await LeaveTheSameState(async () => $"{await Spendable(vault, _asker)} {await Spendable(vault, Minter)}");
                    await AdvanceTo(Tip + BtcAttestRules.HeldForBookingBlocks + 1);
                    Assert.Equal((VaultWithdrawalState.Pinned, VaultWithdrawalState.Pinned), States());
                    await Report(_btc.Mine(paid));
                    await SignAndConfirm(WithdrawalRow(waits, vault).Pins.Single());
                    Assert.Equal((VaultWithdrawalState.Settled, VaultWithdrawalState.Settled), States());
                    NothingPaidForNothing(vault);
                }
                else
                {
                    StoreBlocks();
                    await Mine(BtcPaymentBooking.Create(waits, vault, signed.Txid, Signers.Take(3).OrderBy(v => v.Address, StringComparer.Ordinal).Select(v => Word(vault, signed.Txid, waits.Hash, v)), onChain: true, raise: raise));
                    Assert.Equal((VaultWithdrawalState.Settled, signed.Txid), (WithdrawalRow(waits, vault).State, WithdrawalRow(waits, vault).SettledTxid));
                    await AdvanceTo(Tip + BtcAttestRules.HeldForBookingBlocks + 1);
                    Assert.Equal(VaultWithdrawalState.Void, WithdrawalRow(first, vault).State);
                }
                Assert.Equal(0M, await Spendable(vault, _asker));
            }
            finally
            {
                RecordedBlocks = null;
                Use(prior);
            }
        }

        /// <summary>
        /// A withdrawal of one vault paid to the address of another makes a coin there. A withdrawal that waits for it is held when a raised transaction of the first vault confirms
        /// instead, and refunded after that wait. When Bitcoin drops that one too, the withdrawal, or an exit's part, is fixed on its own transaction again and paid by it.
        /// </summary>
        [Theory]
        [InlineData(false, false)]
        [InlineData(false, true)]
        [InlineData(true, true)]
        public async Task OneThatWaitsForACoinAnotherVaultPaid_FollowsThatVaultsTransactions(bool exit, bool droppedAsWell)
        {
            using var rules = new RulesOfTheDevnet();
            using var rule = new OtherCoinsFrom(1);
            var (from, _, _) = await AHoldersBurn();
            var to = await CreateVault(Tip + 1);
            var first = await Mine(SignedBy(Minter, Minter.Address, TransactionType.VBTC_V2_WITHDRAWAL_REQUEST,
                new { Function = "VBTCWithdrawalRequest()", ContractUID = from, BTCAddress = to.Address, Amount = 0.002M, FeeRate = 10, UniqueId = Guid.NewGuid().ToString("N") }));
            await Mine(AtRate(BtcWithdrawals.FeeBumpFunction, first, from, 25, Minter));
            var (lower, higher) = (WithdrawalRow(first, from).Pins[0], WithdrawalRow(first, from).Pins[1]);
            var before = _btc.Tip;
            await SignAndConfirm(lower);
            var burn = NewBurn();
            VfxTx waits;
            if (exit)
            {
                var lockId = await Lock(to.Uid, 0.001M);
                AttestHoldersBurn(burn, 100_000);
                waits = await Mine(HoldersExit(burn, (lockId, to.Uid, 0.001M)));
            }
            else
            {
                await Mine(Transfer(to.Uid, 0.001M));
                waits = await Mine(Request(to.Uid, 0.001M, _holder));
            }
            VaultWithdrawalRow Row() => exit ? Part(burn, to.Uid) : WithdrawalRow(waits, to.Uid);
            var own = Row().Pins.Single();
            Assert.Equal(new[] { BtcAttestStore.OutpointKey(lower.Txid, 0) }, own.Inputs);
            await Reorganise(before);
            Assert.Equal(VaultWithdrawalState.Pinned, Row().State);
            await SignAndConfirm(higher);
            Assert.Equal(exit ? VaultWithdrawalState.Waiting : VaultWithdrawalState.Held, Row().State);
            Assert.Equal(0M, await Spendable(to.Uid, _holder));
            if (!droppedAsWell)
            {
                await AdvanceTo(Tip + BtcAttestRules.HeldForBookingBlocks + 1);
                Assert.Equal((VaultWithdrawalState.Void, 0.001M), (Row().State, await Spendable(to.Uid, _holder)));
                return;
            }
            await Reorganise(before);
            Assert.Equal((VaultWithdrawalState.Pinned, own.Txid, false), (Row().State, Row().Pins.Single().Txid, Row().Pins.Single().Dead));
            await SignAndConfirm(lower);
            await SignAndConfirm(own);
            Assert.Equal((VaultWithdrawalState.Settled, own.Txid, 0M), (Row().State, Row().SettledTxid, await Spendable(to.Uid, _holder)));
            NothingPaidForNothing(to.Uid);
        }

        /// <summary>
        /// One settled by an equal one's payment and dropped with it can be released, or its fee raised, on the coins of that payment. Whoever signed its own transaction, on
        /// other coins, gives no share for that while it may still confirm, and does once another transaction has spent its coin.
        /// </summary>
        [Theory]
        [InlineData(BtcWithdrawals.ReleaseFunction)]
        [InlineData(BtcWithdrawals.FeeBumpFunction)]
        public async Task NothingOnOtherCoinsIsSigned_WhileTheTransactionSignedBeforeMayConfirm(string function)
        {
            using var rules = new RulesOfTheDevnet();
            using var node = new Carrying(this);
            using var holders = new KeyHolders(this);
            using var rule = new OtherCoinsFrom(1);
            var (vault, one, _, ones, twos) = await TwoRemoved(holders);
            await Mine(one);
            Assert.Equal(ones.Txid, WithdrawalRow(one, vault).Pins.Single().Txid);
            var before = _btc.Tip;
            await SignAndConfirm(twos);
            await SignAndConfirm(ones);
            await Reorganise(before);
            await Mine(AtRate(function, one, vault, 30, _asker));
            var asked = WithdrawalRow(one, vault).Pins.Last();
            Assert.Equal(twos.Inputs, asked.Inputs);
            var (ok, why) = await FrostStartup.CheckPriorSignedTransactionAsync(vault, one.Hash, asked.Txid, asked.Inputs);
            Assert.False(ok);
            Assert.Contains(ones.Txid, why);
            await SignAndConfirm(WithdrawalRow(await Mine(Request(vault, 0.001M)), vault).Pins.Single(p => p.Inputs.SequenceEqual(ones.Inputs)));
            Assert.True((await FrostStartup.CheckPriorSignedTransactionAsync(vault, one.Hash, asked.Txid, asked.Inputs)).Ok);
        }

        /// <summary>
        /// Three equal ones are signed for and removed by a rewind, the first (an exit's part or a withdrawal) is back. Their payments confirm, Bitcoin drops some and they confirm
        /// again, the others come back, and later withdrawals are fixed on the change of what confirmed, all in an order drawn from the seed. Once every payment has
        /// confirmed and is booked, each of the three is settled by one of them, none by two and none refunded; and a later one is paid by the chain when Bitcoin paid it, and not left waiting.
        /// </summary>
        [Theory]
        [InlineData(20)]
        [InlineData(26)]
        [InlineData(89)]
        [InlineData(163)]
        public async Task PaymentsOfThreeEqualOnes_ThatBitcoinDropsAndConfirmsAgain_PayOneEach_InWhateverOrder(int seed)
        {
            using var rules = new RulesOfTheDevnet();
            using var node = new Carrying(this);
            using var holders = new KeyHolders(this);
            using var rule = new OtherCoinsFrom(1);
            var (random, exit) = (new Random(seed), seed % 3 == 0);
            var (vault, lockId, burn) = await AHoldersBurn(keyHolders: Signers);
            var script = NBitcoin.Script.FromHex(BtcAttestStore.ScriptRowForVault(vault)!.ScriptHex);
            foreach (var _ in new int[2]) await Deposit(script, 1_000_000);
            var who = new[] { Funded(), _holder, _asker = Funded() };
            foreach (var v in who.Skip(exit ? 1 : 0)) await Mine(Transfer(vault, 0.004M, to: v));
            var requests = who.Select((v, i) => i == 0 && exit ? HoldersExit(burn, (lockId, vault, 0.004M)) : Request(vault, 0.004M, v, feeRate: 9 - i)).ToArray();
            VaultWithdrawalRow? RowOf(int i) => i == 0 && exit ? Part(burn, vault) : BtcAttestStore.Withdrawal(BtcWithdrawals.RefOf(requests[i].Hash, vault));
            var pins = new VaultPin[3];
            await ARestoreRemoves(async () =>
            {
                foreach (var r in requests) await Mine(r);
                for (var i = 0; i < 3; i++)
                {
                    pins[i] = RowOf(i)!.Pins.Last();
                    if (i > 0 || !exit) holders.SignedFor(vault, requests[i].Hash, pins[i]);
                }
            });
            if (exit) holders.Signed(vault, burn, pins[0]);
            await holders.Answer();
            await Mine(requests[0]);

            var (start, done, log) = (_btc.Tip, new List<(string Txid, long Height)>(), new List<string>());
            var payments = pins.Select(p => BtcTx.Parse(p.TxHex, NBitcoin.Network.Main)).ToList();
            var later = new List<VfxTx>();
            bool IsDone(BtcTx tx) => done.Any(d => d.Txid == tx.GetHash().ToString());
            string Coin(NBitcoin.TxIn i) => BtcAttestStore.OutpointKey(i.PrevOut.Hash.ToString(), i.PrevOut.N);
            bool May(BtcTx tx) => !IsDone(tx) && tx.Inputs.All(i => BtcAttestStore.Coin(Coin(i))?.Status is VaultCoinStatus.Unspent or VaultCoinStatus.Pinned);
            async Task Confirm(params BtcTx[] txs)
            {
                if (txs.Length == 0) return;
                var at = _btc.Mine(txs);
                done.AddRange(txs.Select(t => (t.GetHash().ToString(), at)));
                log.Add($"confirms {string.Join("+", txs.Select(t => payments.IndexOf(t)))}");
                await Report(at);
            }
            async Task ConfirmLater(bool all)
            {
                foreach (var r in later)
                    if (WithdrawalRow(r, vault) is { State: VaultWithdrawalState.Pinned } row && (all || random.Next(2) == 0) && BtcTx.Parse(row.Pins.Last(p => !p.Dead).TxHex, NBitcoin.Network.Main) is var tx && May(tx)
                        && !payments.Any(p => !IsDone(p) && p.Inputs.Select(Coin).Intersect(tx.Inputs.Select(Coin)).Any())) await Confirm(tx);
            }
            for (var step = 0; step < 30; step++)
                switch (random.Next(7))
                {
                    case 0 or 1:
                        await Confirm(payments.Where(May).OrderBy(_ => random.Next()).Take(random.Next(4) == 0 ? 2 : 1).ToArray());
                        break;
                    case 2 or 3 when done.Count > 0:
                        var to = random.Next(2) == 0 ? start : done[random.Next(done.Count)].Height - 1;
                        await Reorganise(to);
                        done.RemoveAll(d => d.Height > to);
                        log.Add($"drops all above {to - start}");
                        break;
                    case 4 when 1 + random.Next(2) is var back && RowOf(back) == null && await Spendable(vault, who[back]) >= 0.004M:
                        await Mine(requests[back]);
                        log.Add($"{back} is back");
                        break;
                    case 5 when later.Count < 6:
                        later.Add(await Mine(Request(vault, 0.0007M)));
                        break;
                    case 6: await ConfirmLater(false); break;
                }
            for (var pass = 0; pass < 12 && (!payments.All(IsDone) || later.Any(r => WithdrawalRow(r, vault).State == VaultWithdrawalState.Pinned)); pass++)
            {
                foreach (var tx in payments.Where(May).ToList()) await Confirm(tx);
                await ConfirmLater(true);
            }
            HeldForLong();
            for (var pass = 0; pass < 2; pass++) await TheValidatorsBook();
            var told = $"seed {seed}: {string.Join("; ", log)}";
            Assert.True(payments.All(IsDone), told);
            Assert.True(payments.Select(p => p.GetHash().ToString()).ToHashSet().SetEquals(Enumerable.Range(0, 3).Select(i => RowOf(i)?.SettledTxid ?? "none")), told);
            Assert.All(who.Skip(exit ? 1 : 0), v => Assert.True(Spendable(vault, v).Result == 0M, told));
            Assert.All(later, r => Assert.True(WithdrawalRow(r, vault) is var row && row.State != VaultWithdrawalState.Pinned
                && row.Pins.Any(p => done.Any(d => d.Txid == p.Txid)) == (row.State == VaultWithdrawalState.Settled), $"{told}: {row.State} {row.WaitingReason}"));
            NothingPaidForNothing(vault);
        }
    }
}
