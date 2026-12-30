using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NBitcoin;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using Xunit;
using BtcTx = NBitcoin.Transaction;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From <see cref="Globals.WithdrawalWorkInTurnsHeight"/> which withdrawals a payment takes the coins of, and which of them are held for its booking, is decided in
    /// the block of the report that shows it, whatever waits: the vault's next payments and shares go by it. Only the coins the payment left them are freed in turns. Of
    /// more than a block has room for, the rest are held at their turn too, and are as open to a payment meanwhile as if they were held.
    /// </summary>
    public partial class BtcAttest23_PaymentAttributionTests
    {
        /// <summary>Whether withdrawals are held for the booking of a payment the chain never fixed, in place of closed. Undone when disposed.</summary>
        private static IDisposable Bookings(bool held)
        {
            var prior = Globals.SignedPaymentSettlesHeight;
            Globals.SignedPaymentSettlesHeight = held ? 1 : long.MaxValue;
            return new PutBack(() => Globals.SignedPaymentSettlesHeight = prior);
        }

        private static long HeldUntil(VfxTx request, string vault) => Row(request, vault).HeldUntilVfxHeight ?? 0;

        /// <summary>
        /// A payment the chain never fixed takes a coin of each of several withdrawals: all are held in the report's own block, and the blocks after it free their
        /// other coins, one a block here. Everybody is left with what one block doing it all leaves. A Bitcoin rewind halfway fixes all of them again, on all their coins.
        /// With room for one (<paramref name="atOnce"/>) the others are held, and their coins freed, at their turn.
        /// </summary>
        [Theory]
        [InlineData(false, null)]
        [InlineData(true, null)]
        [InlineData(false, 1)]
        [InlineData(true, 1)]
        public async Task WithdrawalsAPaymentTakesACoinOf_AreHeldInItsBlock_AndTheirOtherCoinsAreFreedInTurns(bool rewound, int? atOnce)
        {
            const int withdrawals = 4;
            using var rules = ClosesInTurns(inTurns: true, units: 0);
            using var bookings = Bookings(true);
            await Start();
            var vault = await FixedOnCoinsOfTheirOwn(withdrawals, 2);
            BtcWithdrawals.MostHeldAtOnceForTests = atOnce;
            var spentAt = await MineAndReport(SpendOf(vault.First));
            var reportedAt = Tip;
            void HeldAfter(int turns)
            {
                for (var i = 0; i < withdrawals; i++)
                {
                    var from = i < (atOnce ?? withdrawals) ? reportedAt : reportedAt + i + 1;                       // the block of the report, or of its turn
                    Assert.Equal(i < Math.Max(atOnce ?? withdrawals, turns) ? (VaultWithdrawalState.Held, from + BtcAttestRules.HeldForBookingBlocks) : (VaultWithdrawalState.Pinned, 0),
                        (Row(vault.Requests[i], vault.Uid).State, HeldUntil(vault.Requests[i], vault.Uid)));
                }
            }
            HeldAfter(0);
            Assert.Equal(vault.First, Waiting());
            Assert.Equal(withdrawals * OneCoin, BtcAttestStore.Total(vault.Uid).PinnedSats);
            await Backed(vault.Uid);

            BtcWithdrawals.CloseTurnUnitsForTests = 1;
            for (var freed = 1; freed <= (rewound ? 2 : withdrawals); freed++)
            {
                await Apply(Tip + 1);
                HeldAfter(freed);
                Assert.Equal(vault.First.Skip(freed), Waiting());
                Assert.Equal((withdrawals - freed) * OneCoin, BtcAttestStore.Total(vault.Uid).PinnedSats);
            }
            if (rewound)
            {
                await Reorganise(spentAt - 1);
                Assert.Empty(Waiting());
                foreach (var row in vault.Requests.Select(r => Row(r, vault.Uid)))
                {
                    Assert.Equal((VaultWithdrawalState.Pinned, (bool?)null), (row.State, row.CoinsToFree));
                    Assert.All(row.Pins.Single().Inputs, c => Assert.Equal((VaultCoinStatus.Pinned, row.Ref), (Coin(c).Status, Coin(c).PinnedToRef)));
                }
                await Backed(vault.Uid);
                await MineAndReport(vault.Requests.Select(r => BtcTx.Parse(Row(r, vault.Uid).Pins.Single().TxHex, Network.Main)).ToArray());
                Assert.All(StatesOf(vault), s => Assert.Equal(VaultWithdrawalState.Settled, s));
                return;
            }
            var inTurn = await Left(vault);
            await Apply(Tip + 1);
            Assert.Equal(0, BtcWithdrawals.CloseUnitsForTests);                                                   // nothing is left to do

            BtcWithdrawals.CloseTurnUnitsForTests = long.MaxValue;
            BtcWithdrawals.MostHeldAtOnceForTests = null;
            var byOneBlock = await FixedOnCoinsOfTheirOwn(withdrawals, 2);
            await MineAndReport(SpendOf(byOneBlock.First));
            Assert.Equal(await Left(byOneBlock), inTurn);

            BtcWithdrawals.CloseTurnUnitsForTests = null;                                                        // nobody booked it: each is refunded
            await Apply(vault.Requests.Max(r => HeldUntil(r, vault.Uid)) + 1);
            Assert.All(StatesOf(vault), s => Assert.Equal(VaultWithdrawalState.Void, s));
            await Backed(vault.Uid);
        }

        /// <summary>
        /// Another withdrawal of the vault is fixed while one is held for its payment and no closing has had its turn. The payment that one waits for
        /// is not lost to the vault, so the other is paid in full. Taken for lost, it left the other short by half. One that a payment pays itself is
        /// held in its block even when that has no room for others.
        /// </summary>
        [Theory]
        [InlineData(true, null)]
        [InlineData(true, 0)]
        [InlineData(false, null)]
        public async Task AWithdrawalFixedWhileAnotherIsHeldForItsPayment_IsPaidInFull_WhateverStillWaits(bool inTurns, int? atOnce)
        {
            using var rules = ClosesInTurns(inTurns, units: 0);
            BtcWithdrawals.MostHeldAtOnceForTests = atOnce;
            using var bookings = Bookings(true);
            var prior = Globals.VaultShortfallSharedFromStartHeight;
            try
            {
                Globals.VaultShortfallSharedFromStartHeight = 1;
                await Start();
                var vault = await CreateVault(Tip + 1, keyHolders: Signers);
                await MineAndReport(Pay(null, (vault.Script, 40_000), (vault.Script, 41_000)));
                await Mine(Transfer(vault.Uid, 0.00081M));                                                        // the holder has all of it
                var first = await Mine(RequestTx(vault.Uid, 0.0004M));
                var pin = Row(first, vault.Uid).Pins.Single();
                await MineAndReport(Pay(pin.Inputs.Select(At), (Destination, pin.DestinationSats - 1_500)));      // signed at a higher fee
                Assert.Equal(VaultWithdrawalState.Held, Row(first, vault.Uid).State);

                var second = await Mine(SignedBy(_holder, _holder.Address, TransactionType.VBTC_V2_WITHDRAWAL_REQUEST, new
                {
                    Function = "VBTCWithdrawalRequest()", ContractUID = vault.Uid, BTCAddress = Elsewhere().GetDestinationAddress(Network.Main)!.ToString(),
                    Amount = 0.0004M, FeeRate = 10, UniqueId = Guid.NewGuid().ToString("N"),
                }));
                Assert.Equal((VaultWithdrawalState.Pinned, 0L), (Row(second, vault.Uid).State, Row(second, vault.Uid).ShortfallShareSats));
            }
            finally { Globals.VaultShortfallSharedFromStartHeight = prior; }
        }

        /// <summary>A payment the chain never fixed settles the withdrawal it pays by its first coin, and spends coins of others too: those are held in that block as well, however many coins on.</summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task APaymentThatSettlesOneWithdrawal_HasTheOthersWhoseCoinsItTakesHeld(bool inTurns)
        {
            using var rules = ClosesInTurns(inTurns, units: 0);
            using var bookings = Bookings(true);
            await Start();
            var vault = await FixedOnCoinsOfTheirOwn(3, 1);
            var payment = PaymentOf(vault.First, 3 * OneCoin, vault.Script, 35_000, 35_000 - Row(vault.Requests[0], vault.Uid).Pins.Single().DestinationSats);
            await MineAndReport(payment);
            Assert.Equal(new[] { VaultWithdrawalState.Settled, VaultWithdrawalState.Held, VaultWithdrawalState.Held }, StatesOf(vault));
            Assert.Equal(inTurns ? vault.First.Skip(1) : Array.Empty<string>(), Waiting());
            await Backed(vault.Uid);
        }

        /// <summary>
        /// A payment the chain never fixed takes the coins of three equal withdrawals and pays them nothing. Their own payments, signed on the same chain, come after it: each
        /// settles one of them in its report's block, held or still to be held, and the third is left for its booking.
        /// </summary>
        [Theory]
        [InlineData(true, null)]
        [InlineData(true, 1)]
        [InlineData(true, 0)]
        [InlineData(false, null)]
        public async Task APaymentOfAWithdrawalWhoseCoinsAnotherTook_SettlesIt_WhetherItIsHeldYetOrNot(bool inTurns, int? atOnce)
        {
            using var rules = ClosesInTurns(inTurns, units: 0);
            using var bookings = Bookings(true);
            await Start();
            var vault = await FixedOnCoinsOfTheirOwn(3, 2);
            var own = Row(vault.Requests[0], vault.Uid).Pins.Single().DestinationSats;
            BtcTx ItsOwn()
            {
                var free = Free(vault.Uid).Last();                                                               // the owner's coin, and then its change
                return PaymentOf(new[] { free.Outpoint }, free.ValueSats, vault.Script, (long)(AmountOn(2) * 100_000_000M), (long)(AmountOn(2) * 100_000_000M) - own);
            }
            BtcWithdrawals.MostHeldAtOnceForTests = atOnce;
            await MineAndReport(SpendOf(vault.First));
            var payments = new List<string>();
            for (var i = 0; i < 2; i++)
            {
                var payment = ItsOwn();
                payments.Add(IdOf(payment));
                await MineAndReport(payment);
                Assert.Equal(payments, vault.Requests.Select(r => Row(r, vault.Uid)).Where(r => r.State == VaultWithdrawalState.Settled).Select(r => r.SettledTxid!).OrderBy(payments.IndexOf));
            }
            BtcWithdrawals.CloseTurnUnitsForTests = null;
            await Apply(Tip + 1);
            Assert.Empty(Waiting());
            Assert.Equal(new[] { VaultWithdrawalState.Settled, VaultWithdrawalState.Settled, VaultWithdrawalState.Held }, StatesOf(vault).OrderBy(s => s == VaultWithdrawalState.Held));
            Assert.Equal(0, BtcAttestStore.Total(vault.Uid).PinnedSats);
            await Backed(vault.Uid);
        }

        /// <summary>
        /// Many equal withdrawals are each paid by a payment the chain never fixed, at a higher fee, and held for it. A payment at the usual fee comes last: it settles the
        /// oldest that is not held for its own, in one report with the others as in one after them. One report reads each one's own payment a few times at most, not once
        /// for every payment after it.
        /// </summary>
        [Theory]
        [InlineData(true, false)]
        [InlineData(true, true)]
        [InlineData(false, false)]
        [InlineData(false, true)]
        public async Task ManyWithdrawalsHeldForTheirOwnPayments_LeaveTheNextToAnother_EachReadAFewTimes(bool inTurns, bool oneReport)
        {
            const int held = 16;
            using var rules = ClosesInTurns(inTurns, units: null);
            using var bookings = Bookings(true);
            await Start();
            var vault = await FixedOnCoinsOfTheirOwn(held + 3, 1);
            var pins = vault.Requests.Select(r => Row(r, vault.Uid).Pins.Single()).ToList();
            var owed = (long)(AmountOn(1) * 100_000_000M);
            var free = Free(vault.Uid).Last();
            var payments = pins.Take(held).Select(p => PaymentOf(p.Inputs, OneCoin, vault.Script, owed, owed - p.DestinationSats + 1_500)).ToList();
            var last = PaymentOf(new[] { free.Outpoint }, free.ValueSats, vault.Script, owed, owed - pins[0].DestinationSats);
            if (!oneReport) await MineAndReport(payments.ToArray());
            var read = BtcAttestStore.PaymentReadsForTests;
            await MineAndReport(oneReport ? payments.Append(last).ToArray() : new[] { last });
            Assert.InRange(BtcAttestStore.PaymentReadsForTests - read, 1, held * 6);
            Assert.All(StatesOf(vault).Take(held), s => Assert.Equal(VaultWithdrawalState.Held, s));
            Assert.Equal(payments.Select(IdOf), vault.Requests.Take(held).Select(r => Row(r, vault.Uid).HeldForTxid));
            var others = vault.Requests.Skip(held).Select(r => Row(r, vault.Uid)).OrderBy(r => r.Ref, StringComparer.Ordinal).ToList();       // asked for in one block: by reference
            Assert.Equal(new[] { IdOf(last), null, null }, others.Select(r => r.SettledTxid));
            Assert.Equal(new[] { VaultWithdrawalState.Settled, VaultWithdrawalState.Pinned, VaultWithdrawalState.Pinned }, others.Select(r => r.State));
            await Backed(vault.Uid);
        }

        /// <summary>
        /// Five withdrawals are held, and payments that could pay any of them confirm. Each lengthens the wait of the one whose wait ends first, and of more while the block
        /// has room; the rest are refunded when theirs ends. Before the height each payment lengthened every wait, however many: thousands of rows written for each.
        /// </summary>
        [Theory]
        [InlineData(true, 3)]
        [InlineData(true, 0)]
        [InlineData(true, null)]
        [InlineData(false, 0)]
        public async Task APaymentThatCouldPayManyHeld_LengthensTheWaitOfAFewABlock_TheFirstToEndFirst(bool inTurns, int? atOnce)
        {
            const int held = 5;
            using var rules = ClosesInTurns(inTurns, units: null);
            using var bookings = Bookings(true);
            await Start();
            var vault = await FixedOnCoinsOfTheirOwn(held, 1);
            var owed = (long)(AmountOn(1) * 100_000_000M);
            await MineAndReport(SpendOf(vault.First));
            var waits = vault.Requests.Select(r => Row(r, vault.Uid)).OrderBy(r => r.Ref, StringComparer.Ordinal).ToDictionary(r => r.Ref, r => r.HeldUntilVfxHeight!.Value);
            Assert.Equal((held, 1), (waits.Count, waits.Values.Distinct().Count()));
            await MineAndReport(Pay(null, Enumerable.Repeat((vault.Script, 50_000L), 5).ToArray()));

            BtcWithdrawals.MostHeldAtOnceForTests = atOnce;
            async Task ThenPaid(int payments)
            {
                var coins = Free(vault.Uid).Where(c => c.ValueSats == 50_000).Take(payments).ToList();
                Assert.Equal(payments, coins.Count);
                await MineAndReport(coins.Select(c => PaymentOf(new[] { c.Outpoint }, 50_000, vault.Script, owed, 3_000)).ToArray());
                var lengthened = !inTurns ? held : Math.Min(held, Math.Max(payments, (atOnce ?? held) + payments - 1));
                foreach (var reference in waits.OrderBy(w => w.Value).ThenBy(w => w.Key, StringComparer.Ordinal).Take(lengthened).Select(w => w.Key).ToList())
                    waits[reference] = Tip + BtcAttestRules.HeldForBookingBlocks;
                Assert.Equal(waits, waits.Keys.ToDictionary(r => r, r => BtcAttestStore.Withdrawal(r)!.HeldUntilVfxHeight!.Value));
            }
            await ThenPaid(1);
            await ThenPaid(2);                                                                                    // the first takes the room, the second has one
            await ThenPaid(1);
            await ThenPaid(1);

            BtcWithdrawals.MostHeldAtOnceForTests = null;
            var ends = waits.Values.Min();
            await Apply(ends + 1);
            Assert.All(waits, w => Assert.Equal(w.Value == ends ? VaultWithdrawalState.Void : VaultWithdrawalState.Held, BtcAttestStore.Withdrawal(w.Key)!.State));
            await Backed(vault.Uid);
        }

        /// <summary>
        /// A withdrawal with one transaction, on a coin another withdrawal's transaction spent and on a second one: it is to be closed for the first. A payment the chain never
        /// fixed then takes the second as well. It is not held for that, nor settled by it, and is refunded: with every closing at once it was by then. With a
        /// transaction left that needs neither coin it is not closed; a payment takes that one's coin too, and only then is it held.
        /// </summary>
        [Theory]
        [InlineData(true, false)]
        [InlineData(false, false)]
        [InlineData(true, true)]
        [InlineData(false, true)]
        public async Task AWithdrawalThatWaitsToBeClosed_IsAsClosedForTheNextPayment(bool inTurns, bool oneIsLeft)
        {
            using var rules = ClosesInTurns(inTurns, units: 0);
            using var bookings = Bookings(true);
            await Start();
            var vault = await FixedOnCoinsOfTheirOwn(2, oneIsLeft ? 3 : 2);
            var (row, other) = (Row(vault.Requests[0], vault.Uid), Row(vault.Requests[1], vault.Uid));
            var (its, taken) = (row.Pins.Single().Inputs, other.Pins.Single().Inputs[0]);
            // What a takeover leaves: its transaction needs a coin of the other's. The one that is left is on its last coin alone.
            row.Pins[0].Inputs = new List<string> { its[0], taken };
            if (oneIsLeft)
                row.Pins.Add(new VaultPin
                {
                    Txid = IdOf(SpendOf(its.Skip(2))), TxHex = SpendOf(its.Skip(2)).ToHex(), Inputs = its.Skip(2).ToList(), DestinationSats = row.Pins[0].DestinationSats,
                    FeeSats = row.Pins[0].FeeSats, FeeRate = row.Pins[0].FeeRate, PinnedAtVfxHeight = row.Pins[0].PinnedAtVfxHeight,
                });
            BtcAttestStore.SaveWithdrawal(row);
            var (coin, was) = (Coin(taken), Coin(taken));
            coin.AlsoPinnedTo = new List<string> { row.Ref };
            BtcAttestStore.SaveCoin(coin, was);

            await MineAndReport(BtcTx.Parse(other.Pins.Single().TxHex, Network.Main));
            Assert.Equal(VaultWithdrawalState.Settled, Row(vault.Requests[1], vault.Uid).State);
            Assert.Equal(inTurns || oneIsLeft ? VaultWithdrawalState.Pinned : VaultWithdrawalState.Void, Row(vault.Requests[0], vault.Uid).State);

            var next = oneIsLeft ? its[2] : its[0];
            var payment = PaymentOf(new[] { next }, OneCoin, vault.Script, 38_000, 3_000);                         // elsewhere than it is owed: not its amount
            await MineAndReport(payment);
            row = Row(vault.Requests[0], vault.Uid);
            if (oneIsLeft)
            {
                Assert.Equal((VaultWithdrawalState.Held, IdOf(payment)), (row.State, row.HeldForTxid));
                Assert.Equal(new[] { true, false }, row.Pins.Select(p => p.Dead));
            }
            else Assert.Equal(inTurns ? VaultWithdrawalState.Pinned : VaultWithdrawalState.Void, row.State);

            BtcWithdrawals.CloseTurnUnitsForTests = null;
            await Apply(Tip + 1);
            Assert.Empty(Waiting());
            Assert.Equal(oneIsLeft ? VaultWithdrawalState.Held : VaultWithdrawalState.Void, Row(vault.Requests[0], vault.Uid).State);
        }

        /// <summary>
        /// Key holders vouch for a payment they signed for a withdrawal that another one settled meanwhile: an equal one that is open is owed it. One that only waits to be
        /// closed, asked for before it, is not: it is refunded at its turn, and the open one would be left on a transaction its holders do not sign.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task APaymentOwedToAnEqualWithdrawal_IsNotOwedToOneThatWaitsToBeClosed(bool inTurns)
        {
            using var node = new Settling(Signers);
            using var rules = ClosesInTurns(inTurns, units: 0);
            using var bookings = Bookings(true);
            var prior = Globals.SignedExitPaymentSettlesHeight;
            try
            {
                Globals.SignedExitPaymentSettlesHeight = 1;
                var vault = await StoredChainWithAVaultTheValidatorsHold();
                for (var i = 0; i < 3; i++) await CoinArrives(vault.Address);
                await MineStored(Transfer(vault.Uid, 0.0004M));
                var (closing, settled, open) = (await MineStored(RequestTx(vault.Uid, 0.0003M)), await MineStored(RequestTx(vault.Uid, 0.0003M)), await MineStored(RequestTx(vault.Uid, 0.0003M)));
                var holder = await Spendable(vault.Uid, _holder);
                // The first one's transaction needs the second one's coin as well, which that one's own transaction then spends.
                var (row, shared) = (Row(closing, vault.Uid), Row(settled, vault.Uid).Pins.Single().Inputs.Single());
                row.Pins[0].Inputs.Add(shared);
                BtcAttestStore.SaveWithdrawal(row);
                var (coin, was) = (Coin(shared), Coin(shared));
                coin.AlsoPinnedTo = new List<string> { row.Ref };
                BtcAttestStore.SaveCoin(coin, was);
                await MineAndReport(NewestPaymentOf(settled, vault.Uid));
                Assert.Equal(VaultWithdrawalState.Settled, Row(settled, vault.Uid).State);
                Assert.Equal(inTurns ? VaultWithdrawalState.Pinned : VaultWithdrawalState.Void, Row(closing, vault.Uid).State);

                var free = Free(vault.Uid).First();
                var payment = Pay(new[] { At(free.Outpoint) }, (Destination, 27_000), (vault.Script, free.ValueSats - 30_000));      // at a higher fee than any was fixed with
                await MineAndReport(payment);
                var kept = BtcAttestStore.Payment(IdOf(payment), vault.Uid)!;
                Assert.Null(kept.ClaimedByRef);
                // One operation looks through the vault's rows once, and again when a coin's place is given or taken: without it the first is as open as the others.
                using (VaultFigureReads.Open())
                {
                    var paid = Row(settled, vault.Uid);
                    string? Owed() => BtcWithdrawals.OwedInstead(paid, kept, Tip + 1, null)?.Ref;
                    Assert.Equal(Row(open, vault.Uid).Ref, Owed());
                    var read = BtcAttestStore.WithdrawalReadsForTests;
                    Assert.Equal(Row(open, vault.Uid).Ref, Owed());
                    Assert.Equal(2, BtcAttestStore.WithdrawalReadsForTests - read);                                // the one found, here and there; the first is not asked again
                    if (inTurns)
                        using (StateWriteContext.WritingAt(Tip))
                        {
                            var place = Coin(shared).HoldersToClose;
                            BtcAttestStore.SavePlacesToClose(new[] { shared }, null);
                            Assert.Equal(row.Ref, Owed());
                            BtcAttestStore.SavePlacesToClose(new[] { shared }, place);
                            Assert.Equal(Row(open, vault.Uid).Ref, Owed());
                        }
                }
                await Mine(BtcPaymentBooking.Create(settled, vault.Uid, IdOf(payment), Vouch(vault.Uid, IdOf(payment), settled.Hash, Signers.Take(3)), onChain: true, raise: Raise(vault.Uid, settled.Hash, 40)));
                PaidBy(payment, open, vault.Uid);

                BtcWithdrawals.CloseTurnUnitsForTests = null;
                await Apply(Tip + 1);
                Assert.Equal(VaultWithdrawalState.Void, Row(closing, vault.Uid).State);
                Assert.Equal(holder + 0.0003M, await Spendable(vault.Uid, _holder));
            }
            finally { Globals.SignedExitPaymentSettlesHeight = prior; }
        }

        /// <summary>
        /// Key holders vouch for a payment they signed for a settled withdrawal while many equal ones asked for before the open one wait to be closed. The payment is owed to
        /// the open one, and none of those that wait is read again whole, with all its coins: thousands of them took a block many seconds. One of them that has a
        /// transaction left, or that will be held, is as open as any, and first.
        /// </summary>
        [Theory]
        [InlineData("all are closed at their turn")]
        [InlineData("one can still confirm")]
        [InlineData("one will be held")]
        [InlineData("one is held at the later of its coins")]
        public async Task ABookingWhileManyWaitToBeClosed_LooksPastThem_WithoutReadingEachAgain(string among)
        {
            const int waiting = 12;
            static string FakeTxid() => Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
            using var node = new Settling(Signers);
            using var rules = ClosesInTurns(inTurns: true, units: 0);
            using var bookings = Bookings(true);
            var prior = Globals.SignedExitPaymentSettlesHeight;
            try
            {
                Globals.SignedExitPaymentSettlesHeight = 1;
                var vault = await StoredChainWithAVaultTheValidatorsHold();
                for (var i = 0; i < 3; i++) await CoinArrives(vault.Address);
                await MineStored(Transfer(vault.Uid, 0.0004M));
                var (closing, settled, open) = (await MineStored(RequestTx(vault.Uid, 0.0003M)), await MineStored(RequestTx(vault.Uid, 0.0003M)), await MineStored(RequestTx(vault.Uid, 0.0003M)));
                // The first one's transaction needs the second one's coin as well, which that one's own transaction then spends.
                var (row, shared) = (Row(closing, vault.Uid), Row(settled, vault.Uid).Pins.Single().Inputs.Single());
                row.Pins[0].Inputs.Add(shared);
                BtcAttestStore.SaveWithdrawal(row);
                var (coin, was) = (Coin(shared), Coin(shared));
                coin.AlsoPinnedTo = new List<string> { row.Ref };
                BtcAttestStore.SaveCoin(coin, was);
                await MineAndReport(NewestPaymentOf(settled, vault.Uid));
                Assert.Equal((VaultWithdrawalState.Settled, VaultWithdrawalState.Pinned), (Row(settled, vault.Uid).State, Row(closing, vault.Uid).State));

                // As many more like it: each on three coins, the first of them spent by that same transaction, and one of them another way.
                var different = "";
                using (StateWriteContext.WritingAt(Tip))
                    for (var i = 1; i < waiting; i++)
                    {
                        var (like, coins) = (Row(closing, vault.Uid), Enumerable.Range(0, 3).Select(_ => $"{FakeTxid()}:0").ToList());
                        (like.Ref, like.RequestHash) = ($"{i:x16}{like.Ref[16..]}", $"{i:x16}{like.RequestHash[16..]}");
                        (like.Pins[0].Txid, like.Pins[0].Inputs) = (FakeTxid(), coins);
                        var (spentBy, place) = (new Dictionary<string, string> { [coins[0]] = Coin(shared).SpentByTxid! }, Coin(shared).HoldersToClose!.Value + 3 * i);
                        if (i == waiting / 2 && among != "all are closed at their turn")
                        {
                            different = like.Ref;
                            if (among == "one will be held") spentBy[coins[0]] = FakeTxid();
                            else
                            {
                                like.Pins[0].Inputs = coins.Take(1).ToList();
                                like.Pins.Add(new VaultPin { Txid = FakeTxid(), Inputs = coins.Skip(1).ToList(), DestinationSats = like.Pins[0].DestinationSats, FeeSats = like.Pins[0].FeeSats });
                                if (among == "one is held at the later of its coins") spentBy[coins[2]] = FakeTxid();
                            }
                        }
                        BtcAttestStore.SaveWithdrawal(like);
                        for (var c = 0; c < coins.Count; c++)
                        {
                            var one = Coin(c == 0 ? shared : row.Pins[0].Inputs[0]);
                            (one.Outpoint, one.PinnedToRef, one.AlsoPinnedTo) = (coins[c], like.Ref, null);
                            if (spentBy.TryGetValue(coins[c], out var by)) (one.Status, one.SpentByTxid, one.HoldersToClose) = (VaultCoinStatus.Spent, by, place + c);
                            BtcAttestStore.SaveCoin(one, null);
                        }
                    }

                var free = Free(vault.Uid).First();
                var payment = Pay(new[] { At(free.Outpoint) }, (Destination, 27_000), (vault.Script, free.ValueSats - 30_000));      // at a higher fee than any was fixed with
                var kept = new VaultPaymentRow
                {
                    Txid = IdOf(payment), SmartContractUID = vault.Uid, TxHex = payment.ToHex(), InputSats = free.ValueSats, SeenAtVfxHeight = Tip,
                    Outputs = payment.Outputs.Select(o => new BtcTxOutput { ScriptHex = o.ScriptPubKey.ToHex(), Sats = o.Value.Satoshi }).ToList(),
                };
                using (VaultFigureReads.Open())
                {
                    var (paid, owedTo) = (Row(settled, vault.Uid), different != "" ? different : Row(open, vault.Uid).Ref);
                    var read = BtcAttestStore.WithdrawalReadsForTests;
                    Assert.Equal(owedTo, BtcWithdrawals.OwedInstead(paid, kept, Tip + 1, null)?.Ref);
                    Assert.InRange(BtcAttestStore.WithdrawalReadsForTests - read, 1, 4);
                    using (StateWriteContext.WritingAt(Tip)) BtcAttestStore.SaveWithdrawal(Row(closing, vault.Uid));       // one written meanwhile still waits
                    Assert.Equal(owedTo, BtcWithdrawals.OwedInstead(paid, kept, Tip + 1, null)?.Ref);
                }
            }
            finally { Globals.SignedExitPaymentSettlesHeight = prior; }
        }
    }
}
