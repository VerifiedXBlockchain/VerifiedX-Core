using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NBitcoin;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Models;
using Xunit;
using BtcTx = NBitcoin.Transaction;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From <see cref="Globals.WithdrawalWorkInTurnsHeight"/> the withdrawals whose coins another Bitcoin transaction spent are closed in turns:
    /// the report's block does a share of the work, the next blocks go on in the order of the spends, and everybody is left with what
    /// one block closing them all left them. What the report shows as paid is settled in its own block. Below the height the report's
    /// block closes them all. Driven through VerifyTX and UpdateTreis.
    /// </summary>
    public partial class BtcAttest23_PaymentAttributionTests
    {
        /// <summary>What closing a withdrawal fixed on one coin counts at least.</summary>
        private const int OneClose = BtcWithdrawals.PinTryCharge + BtcWithdrawals.PinFixCharge + BtcWithdrawals.PinCoinWriteCharge;

        /// <summary>The devnet's rules on withdrawals from block 1, a block's share of the closings <paramref name="units"/> (0: none for now). Undone when disposed.</summary>
        private static IDisposable ClosesInTurns(bool inTurns, long? units)
        {
            var rules = SharesInTurns(inTurns, null);
            BtcWithdrawals.CloseTurnUnitsForTests = units;
            return new PutBack(() =>
            {
                BtcWithdrawals.CloseTurnUnitsForTests = null;
                BtcWithdrawals.MostHeldAtOnceForTests = null;
                BtcWithdrawals.ReportOpenRows.FixedReadTogetherForTests = false;
                BtcAttestRules.StuckPinBlocksOverride = null;
                rules.Dispose();
            });
        }

        /// <summary>A vault and withdrawals of its holder, each fixed on coins of its own: the first coin of each is what another transaction then spends.</summary>
        private sealed record Fixed(string Uid, NBitcoin.Script Script, List<VfxTx> Requests, List<string> First);

        private const long OneCoin = 40_000;
        private static decimal AmountOn(int coins) => (coins * OneCoin - 5_000) / 100_000_000M;

        private async Task<Fixed> FixedOnCoinsOfTheirOwn(int withdrawals, int coinsEach)
        {
            var vault = await CreateVault(Tip + 1, keyHolders: Signers);
            await MineAndReport(Pay(null, Enumerable.Range(0, withdrawals * coinsEach).Select(_ => (vault.Script, OneCoin)).ToArray()));
            var amount = AmountOn(coinsEach);
            await Mine(Transfer(vault.Uid, amount * withdrawals));
            var requests = Enumerable.Range(0, withdrawals).Select(_ => RequestTx(vault.Uid, amount)).ToList();
            foreach (var request in requests)
            {
                var (ok, why) = await Verify(request, Tip + 1);
                Assert.True(ok, why);
            }
            await Apply(Tip + 1, requests.ToArray());
            Assert.All(requests, r => Assert.Equal((VaultWithdrawalState.Pinned, coinsEach), (Row(r, vault.Uid).State, Row(r, vault.Uid).Pins.Single().Inputs.Count)));
            await MineAndReport(Pay(vault.Script, 5_000_000));                                                    // the owner's: the vault is never short below
            return new Fixed(vault.Uid, vault.Script, requests, requests.Select(r => Row(r, vault.Uid).Pins.Single().Inputs[0]).ToList());
        }

        private static OutPoint At(string outpoint) => new(uint256.Parse(outpoint[..64]), uint.Parse(outpoint[65..]));

        /// <summary>A transaction of the vault's key the chain knows nothing of, spending these coins; what it pays is nobody's here.</summary>
        private static BtcTx SpendOf(IEnumerable<string> outpoints)
        {
            var coins = outpoints.ToList();
            return Pay(coins.Select(At), (Elsewhere(), coins.Sum(c => Coin(c).ValueSats) - 2_000));
        }

        private static List<VaultWithdrawalState> StatesOf(Fixed vault) => vault.Requests.Select(r => Row(r, vault.Uid).State).ToList();

        /// <summary>The spent coins still waiting for their turn, the first place first.</summary>
        private static List<string> Waiting() => BtcAttestStore.CoinsToClose(int.MaxValue).Select(c => c.Outpoint).ToList();

        /// <summary>What everybody is left with: the vault's totals, each withdrawal and coin, and what the holder and the owner can spend.</summary>
        private async Task<string> Left(Fixed vault)
        {
            var total = BtcAttestStore.Total(vault.Uid);
            var rows = vault.Requests.Select(r => Row(r, vault.Uid)).Select(r => $"{r.State} {r.Pins.Count(p => p.Dead)}/{r.Pins.Count} {r.HeldForTxid != null} {r.SettledTxid != null}");
            var requests = vault.Requests.Select(r => Request(r, vault.Uid)).Select(r => $"{r.Status} {r.IsCompleted}");
            var coins = BtcAttestStore.CoinsOf(vault.Uid).Select(c => $"{c.ValueSats} {c.Status} {BtcWithdrawals.RefsOn(c).Count()} {c.HoldersToClose}").OrderBy(c => c, StringComparer.Ordinal);
            return $"held {total.HeldSats}, pinned {total.PinnedSats}, holder {await Spendable(vault.Uid, _holder)}, owner {await Spendable(vault.Uid, Minter)}\n"
                + string.Join("\n", rows.Concat(requests).Concat(coins));
        }

        /// <summary>What the vault holds on Bitcoin is what its holder and its owner can spend and what open withdrawals are owed.</summary>
        private async Task Backed(string vault)
        {
            var open = new[] { VaultWithdrawalState.Waiting, VaultWithdrawalState.Pinned, VaultWithdrawalState.Held }.SelectMany(s => BtcAttestStore.WithdrawalsOf(vault, s)).Sum(w => w.AmountSats);
            Assert.Equal(BtcAttestStore.Total(vault).HeldSats, (long)((await Spendable(vault, Minter) + await Spendable(vault, _holder)) * BtcAttestBalance.SatsPerBtc) + open);
        }

        [Theory]
        [InlineData(true, 1)]                                                                                    // each on one coin, spent
        [InlineData(true, 2)]                                                                                    // each on two, one spent, the other freed
        [InlineData(false, 1)]
        public async Task MoreClosingsThanABlocksPart_AreDoneByTheNextBlocks_InTheOrderOfTheSpends_AndEndAsDoneAtOnce(bool inTurns, int coinsEach)
        {
            const int withdrawals = 7, aBlock = 3;
            var one = OneClose + (coinsEach - 1) * BtcWithdrawals.PinCoinWriteCharge;
            using var rules = ClosesInTurns(inTurns, (aBlock - 1) * (one + BtcWithdrawals.PinCoinWriteCharge) + 1);
            await Start();
            var vault = await FixedOnCoinsOfTheirOwn(withdrawals, coinsEach);
            await MineAndReport(SpendOf(vault.First));
            Assert.All(vault.First, c => Assert.Equal(VaultCoinStatus.Spent, Coin(c).Status));
            if (!inTurns)
            {
                Assert.All(StatesOf(vault), s => Assert.Equal(VaultWithdrawalState.Void, s));                      // one block did it all
                Assert.All(BtcAttestStore.CoinsOf(vault.Uid), c => Assert.Null(c.HoldersToClose));
                return;
            }
            for (var block = 1; block <= 3; block++)
            {
                if (block > 1) await Apply(Tip + 1);
                var done = Math.Min(withdrawals, block * aBlock);
                Assert.Equal(Enumerable.Range(0, withdrawals).Select(i => i < done ? VaultWithdrawalState.Void : VaultWithdrawalState.Pinned), StatesOf(vault));
                Assert.Equal(vault.First.Skip(done), Waiting());
                Assert.Equal(OneCoin * (coinsEach - 1) * (withdrawals - done), BtcAttestStore.Total(vault.Uid).PinnedSats); // the others' are free
                Assert.True(BtcWithdrawals.CloseUnitsForTests <= aBlock * (one + BtcWithdrawals.PinCoinWriteCharge), $"{BtcWithdrawals.CloseUnitsForTests} units in a block");
                Assert.Equal(done * AmountOn(coinsEach), await Spendable(vault.Uid, _holder));
            }
            var inTurn = await Left(vault);
            await Apply(Tip + 1);
            Assert.Equal(0, BtcWithdrawals.CloseUnitsForTests);                                                   // nothing is left to do

            BtcWithdrawals.CloseTurnUnitsForTests = long.MaxValue;
            var atOnce = await FixedOnCoinsOfTheirOwn(withdrawals, coinsEach);
            await MineAndReport(SpendOf(atOnce.First));
            Assert.All(StatesOf(atOnce), s => Assert.Equal(VaultWithdrawalState.Void, s));
            Assert.Equal(await Left(atOnce), inTurn);
        }

        /// <summary>What a closing counts of the block's share goes by the coins of the withdrawal: one for every four it names to look at it, and each one's write.</summary>
        [Theory]
        [InlineData(3)]
        [InlineData(8)]
        public async Task AClosing_CountsByTheCoinsOfTheWithdrawal(int coins)
        {
            using var rules = ClosesInTurns(inTurns: true, units: null);
            await Start();
            var vault = await FixedOnCoinsOfTheirOwn(1, coins);
            await MineAndReport(SpendOf(vault.First));
            Assert.Equal(VaultWithdrawalState.Void, StatesOf(vault).Single());
            Assert.Equal(OneClose + coins / 4 + (coins - 1) * BtcWithdrawals.PinCoinWriteCharge, BtcWithdrawals.CloseUnitsForTests);
        }

        /// <summary>A second report's spends come behind those of the first, and a request that waits for a coin gets one a closing frees in the block that frees it.</summary>
        [Fact]
        public async Task TheSpendsOfALaterReport_WaitBehindTheEarlierOnes_AndAFreedCoinGoesToWhoeverWaitsForIt()
        {
            using var rules = ClosesInTurns(inTurns: true, units: 0);
            await Start();
            var (one, two) = (await FixedOnCoinsOfTheirOwn(3, 2), await FixedOnCoinsOfTheirOwn(3, 1));
            await MineAndReport(SpendOf(two.First));
            await MineAndReport(SpendOf(one.First));
            Assert.Equal(two.First.Concat(one.First), Waiting());
            var places = two.First.Concat(one.First).Select(c => Coin(c).HoldersToClose!.Value).ToList();
            Assert.Equal(places.OrderBy(p => p), places);
            Assert.Equal(places.Count, places.Distinct().Count());

            // All the vault has free goes to one request; the next waits for a coin.
            await Mine(SignedBy(Minter, Minter.Address, TransactionType.VBTC_V2_WITHDRAWAL_REQUEST,
                new { Function = "VBTCWithdrawalRequest()", ContractUID = one.Uid, BTCAddress = BtcDest, Amount = 0.0487M, FeeRate = 10, UniqueId = Guid.NewGuid().ToString("N") }));
            var waits = await Mine(OwnersRequest(one.Uid, 0.0002M));
            Assert.Equal(VaultWithdrawalState.Waiting, Row(waits, one.Uid).State);

            BtcWithdrawals.CloseTurnUnitsForTests = 1;                                                            // one a block
            for (var block = 0; block < 3; block++) await Apply(Tip + 1);
            Assert.All(StatesOf(two), s => Assert.Equal(VaultWithdrawalState.Void, s));
            Assert.All(StatesOf(one), s => Assert.Equal(VaultWithdrawalState.Pinned, s));
            Assert.Equal(VaultWithdrawalState.Waiting, Row(waits, one.Uid).State);
            if ((Tip + 1) % BtcAttestRules.TakeRetryBlocks == 0) await Apply(Tip + 1);
            await Apply(Tip + 1);
            Assert.Equal(VaultWithdrawalState.Pinned, Row(waits, one.Uid).State);
        }

        /// <summary>
        /// A coin held for several withdrawals, each of which took it from one that had stopped moving: they are closed one a block however small a block's
        /// share is, and what looking past those closed already counts never keeps the next from its turn.
        /// </summary>
        [Fact]
        public async Task ACoinHeldForSeveralWithdrawals_HasOneOfThemClosedByEveryBlock_HoweverSmallItsPart()
        {
            using var rules = ClosesInTurns(inTurns: true, units: 1);
            BtcAttestRules.StuckPinBlocksOverride = 3;
            await Start();
            var vault = await CreateVault(Tip + 1, keyHolders: Signers);
            await MineAndReport(Pay(vault.Script, 400_000));
            await Mine(Transfer(vault.Uid, 0.0036M));
            var requests = new List<VfxTx>();
            foreach (var feeRate in new[] { 10, 20, 40, 80 })
            {
                requests.Add(await Mine(SignedBy(_holder, _holder.Address, TransactionType.VBTC_V2_WITHDRAWAL_REQUEST,
                    new { Function = "VBTCWithdrawalRequest()", ContractUID = vault.Uid, BTCAddress = BtcDest, Amount = 0.0009M, FeeRate = feeRate, UniqueId = Guid.NewGuid().ToString("N") })));
                for (var block = 0; block < 5; block++) await Apply(Tip + 1);                                      // it stops moving
            }
            var coin = Row(requests[0], vault.Uid).Pins.Single().Inputs.Single();
            Assert.Equal(requests.Select(r => Row(r, vault.Uid).Ref), BtcWithdrawals.RefsOn(Coin(coin)));

            await MineAndReport(SpendOf(new[] { coin }));
            for (var closed = 1; closed <= requests.Count; closed++)
            {
                if (closed > 1) await Apply(Tip + 1);
                Assert.Equal(requests.Select((_, i) => i < closed ? VaultWithdrawalState.Void : VaultWithdrawalState.Pinned), requests.Select(r => Row(r, vault.Uid).State));
            }
            await Apply(Tip + 1);
            Assert.Empty(Waiting());
            Assert.Equal(0.0036M, await Spendable(vault.Uid, _holder));
        }

        /// <summary>
        /// While closings wait and the block's share is spent, a payment the report shows is settled in the report's own block: by a transaction fixed for its
        /// withdrawal, and by another that pays what an open one is owed. Those still waiting to be closed are asked for the same, and before it: they are as closed,
        /// no payment settles them, and a second one is kept for whoever asks for it next, as when one block closes them all.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task WhatAReportShowsAsPaid_IsSettledInItsBlock_HoweverManyClosingsWait(bool inTurns)
        {
            using var rules = ClosesInTurns(inTurns, units: 0);
            await Start();
            var vault = await FixedOnCoinsOfTheirOwn(5, 1);
            await MineAndReport(SpendOf(vault.First.Take(3)));
            Assert.Equal(inTurns ? vault.First.Take(3) : Array.Empty<string>(), Waiting());
            if (inTurns) Assert.Equal(0M, await Spendable(vault.Uid, _holder));                                   // nothing is refunded before its turn

            var paid = Row(vault.Requests[3], vault.Uid);
            await MineAndReport(BtcTx.Parse(paid.Pins.Single().TxHex, Network.Main));
            Assert.Equal((VaultWithdrawalState.Settled, paid.Pins.Single().Txid), (Row(vault.Requests[3], vault.Uid).State, Row(vault.Requests[3], vault.Uid).SettledTxid));

            // From the owner's coin, to the holder's destination, what each of the others is owed.
            var owed = Row(vault.Requests[4], vault.Uid).Pins.Single();
            BtcTx Payment()
            {
                var free = BtcAttestStore.CoinsOf(vault.Uid).Single(c => c.Status == VaultCoinStatus.Unspent && c.ValueSats > 4_000_000);
                return PaymentOf(new[] { free.Outpoint }, free.ValueSats, vault.Script, 35_000, 35_000 - owed.DestinationSats);
            }
            var (payment, second) = (Payment(), (BtcTx?)null);
            await MineAndReport(payment);
            Assert.Equal((VaultWithdrawalState.Settled, IdOf(payment)), (Row(vault.Requests[4], vault.Uid).State, Row(vault.Requests[4], vault.Uid).SettledTxid));
            await MineAndReport(second = Payment());
            Assert.Null(BtcAttestStore.Payment(IdOf(second), vault.Uid)!.ClaimedByRef);
            Assert.All(StatesOf(vault).Take(3), s => Assert.Equal(inTurns ? VaultWithdrawalState.Pinned : VaultWithdrawalState.Void, s));

            BtcWithdrawals.CloseTurnUnitsForTests = null;
            await Apply(Tip + 1);
            Assert.Empty(Waiting());
            Assert.Equal(new[] { VaultWithdrawalState.Void, VaultWithdrawalState.Void, VaultWithdrawalState.Void, VaultWithdrawalState.Settled, VaultWithdrawalState.Settled }, StatesOf(vault));
            Assert.Equal(3 * AmountOn(1), await Spendable(vault.Uid, _holder));                                          // three refunded, two paid
        }

        /// <summary>A withdrawal that waits to be closed cannot be raised, released, cancelled nor signed for, and nobody takes the coin it waits on.</summary>
        [Fact]
        public async Task WhileItWaits_AWithdrawalCannotBeRaisedReleasedOrCancelled_AndItsCoinIsNotTaken()
        {
            using var rules = ClosesInTurns(inTurns: true, units: 0);
            BtcAttestRules.StuckPinBlocksOverride = 3;
            await Start();
            var vault = await FixedOnCoinsOfTheirOwn(1, 1);
            var request = vault.Requests.Single();
            Assert.True((await Verify(Raise(vault.Uid, request.Hash, 20), Tip + 1)).Ok);
            Assert.True((await Verify(Raise(vault.Uid, request.Hash, 20, release: true), Tip + 1)).Ok);
            await MineAndReport(SpendOf(vault.First));
            for (var block = 0; block < 5; block++) await Apply(Tip + 1);                                         // it has stopped moving

            Assert.False((await Verify(Raise(vault.Uid, request.Hash, 20), Tip + 1)).Ok);
            Assert.False((await Verify(Raise(vault.Uid, request.Hash, 20, release: true), Tip + 1)).Ok);
            Assert.False((await Verify(Cancellation(vault.Uid, request), Tip + 1)).Ok);
            await Mine(SignedBy(Minter, Minter.Address, TransactionType.VBTC_V2_WITHDRAWAL_REQUEST,
                new { Function = "VBTCWithdrawalRequest()", ContractUID = vault.Uid, BTCAddress = BtcDest, Amount = 0.049M, FeeRate = 10, UniqueId = Guid.NewGuid().ToString("N") }));
            var takes = SignedBy(Minter, Minter.Address, TransactionType.VBTC_V2_WITHDRAWAL_REQUEST,
                new { Function = "VBTCWithdrawalRequest()", ContractUID = vault.Uid, BTCAddress = BtcDest, Amount = 0.0001M, FeeRate = 50, UniqueId = Guid.NewGuid().ToString("N") });
            await Mine(takes);
            for (var block = 0; block < BtcAttestRules.TakeRetryBlocks; block++) await Apply(Tip + 1);
            Assert.DoesNotContain(vault.First.Single(), Row(takes, vault.Uid).Pins.SelectMany(p => p.Inputs));
            Assert.Equal(new[] { Row(request, vault.Uid).Ref }, BtcWithdrawals.RefsOn(Coin(vault.First.Single())));

            BtcWithdrawals.CloseTurnUnitsForTests = null;
            await Apply(Tip + 1);
            Assert.Equal(VaultWithdrawalState.Void, Row(request, vault.Uid).State);
            Assert.Equal(AmountOn(1), await Spendable(vault.Uid, _holder));
        }

        /// <summary>
        /// Two withdrawals with the very same Bitcoin transaction, on the same two coins: it paid once, so it settles one of them, by the first coin,
        /// and the other, which still holds the second coin when that is reached, is closed and refunded.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task OneTransactionOfTwoWithdrawals_SettlesOneOfThem_AndTheOtherIsRefunded(bool inTurns)
        {
            using var rules = ClosesInTurns(inTurns, units: 0);
            await Start();
            var (vault, first, second, txid) = await TwoOfOneTransaction(exit: false);
            await MineAndReport(BtcTx.Parse(Row(first, vault).Pins.Last().TxHex, Network.Main));
            var states = new[] { Row(first, vault), BtcAttestStore.Withdrawal(second)! };
            Assert.Equal(txid, Assert.Single(states, r => r.State == VaultWithdrawalState.Settled).SettledTxid);
            Assert.Equal(inTurns ? VaultWithdrawalState.Pinned : VaultWithdrawalState.Void, Assert.Single(states, r => r.State != VaultWithdrawalState.Settled).State);

            BtcWithdrawals.CloseTurnUnitsForTests = null;
            await Apply(Tip + 1);
            states = new[] { Row(first, vault), BtcAttestStore.Withdrawal(second)! };
            Assert.Equal(txid, Assert.Single(states, r => r.State == VaultWithdrawalState.Settled).SettledTxid);
            Assert.Single(states, r => r.State == VaultWithdrawalState.Void);
            Assert.Equal(AmountOn(2), await Spendable(vault, _holder));                                          // one paid, one refunded
            Assert.Empty(Waiting());
        }

        /// <summary>
        /// A withdrawal and an exit part with the very same Bitcoin transaction. It pays the withdrawal. The part is to be paid by another: from the height
        /// the transaction's second coin does not settle it as well, closed and open again since the first. Below it that coin did.
        /// </summary>
        [Theory]
        [InlineData(true, 0)]
        [InlineData(true, null)]
        [InlineData(false, null)]
        public async Task OneTransactionOfAWithdrawalAndAnExitPart_SettlesOneOfThem_AndTheOtherIsStillToBePaid(bool inTurns, int? units)
        {
            using var rules = ClosesInTurns(inTurns, units);
            await Start();
            var (vault, first, second, txid) = await TwoOfOneTransaction(exit: true);
            await MineAndReport(BtcTx.Parse(Row(first, vault).Pins.Last().TxHex, Network.Main));
            BtcWithdrawals.CloseTurnUnitsForTests = null;
            await Apply(Tip + 1);
            Assert.Equal((VaultWithdrawalState.Settled, txid), (Row(first, vault).State, Row(first, vault).SettledTxid));
            var part = BtcAttestStore.Withdrawal(second)!;
            if (!inTurns)
            {
                Assert.Equal((VaultWithdrawalState.Settled, txid), (part.State, part.SettledTxid));
                return;
            }
            Assert.Null(part.SettledTxid);
            Assert.Equal(VaultWithdrawalState.Waiting, part.State);
            Assert.True(part.ReopenedAtBitcoinHeight > 0);
            Assert.False(VBTCBridgeBtcExitState.GetByBurnHash(part.ExitBurnHash!)!.IsComplete);
            Assert.Empty(Waiting());
        }

        /// <summary>
        /// A Bitcoin rewind drops the transaction that spent the coins while closings wait: those closed stay closed, and the withdrawals still waiting hold
        /// their coins again, are given no turn and are paid by their own transactions.
        /// </summary>
        [Fact]
        public async Task ABitcoinRewindHalfway_LeavesTheWithdrawalsNotClosedYet_WithTheirCoins()
        {
            using var rules = ClosesInTurns(inTurns: true, units: 1);
            await Start();
            var vault = await FixedOnCoinsOfTheirOwn(5, 2);
            var spentAt = await MineAndReport(SpendOf(vault.First));
            await Apply(Tip + 1);
            Assert.Equal(2, StatesOf(vault).Count(s => s == VaultWithdrawalState.Void));
            BtcWithdrawals.CloseTurnUnitsForTests = 0;
            await Reorganise(spentAt - 1);
            Assert.Empty(Waiting());
            Assert.Equal(3, StatesOf(vault).Count(s => s == VaultWithdrawalState.Pinned));
            foreach (var row in vault.Requests.Skip(2).Select(q => Row(q, vault.Uid)))
                Assert.All(row.Pins.Single().Inputs, c => Assert.Equal((VaultCoinStatus.Pinned, row.Ref), (Coin(c).Status, Coin(c).PinnedToRef)));
            await Backed(vault.Uid);

            BtcWithdrawals.CloseTurnUnitsForTests = null;
            await Apply(Tip + 1);
            Assert.Equal(3, StatesOf(vault).Count(s => s == VaultWithdrawalState.Pinned));
            await MineAndReport(vault.Requests.Skip(2).Select(q => BtcTx.Parse(Row(q, vault.Uid).Pins.Single().TxHex, Network.Main)).ToArray());
            Assert.Equal(new[] { VaultWithdrawalState.Void, VaultWithdrawalState.Void, VaultWithdrawalState.Settled, VaultWithdrawalState.Settled, VaultWithdrawalState.Settled }, StatesOf(vault));
            Assert.Equal(2 * AmountOn(2), await Spendable(vault.Uid, _holder));
        }

        /// <summary>
        /// A withdrawal with transactions on two coins waits because one coin was spent, and is paid by the other meanwhile. Its turn leaves it paid. Once Bitcoin drops that
        /// payment and spends the other coin too, nothing of it can confirm, and it is closed: the first coin's transaction does not hold it open.
        /// </summary>
        [Fact]
        public async Task AWithdrawalPaidWhileItWaits_IsStillClosed_OnceThatPaymentIsDroppedAndNothingOfItCanConfirm()
        {
            using var rules = ClosesInTurns(inTurns: true, units: 0);
            await Start();
            var vault = await FixedOnCoinsOfTheirOwn(2, 1);
            var (request, other) = (vault.Requests[0], Row(vault.Requests[1], vault.Uid));
            var row = Row(request, vault.Uid);                                                                    // the other's transaction and coin are given to it as well
            row.Pins.Add(other.Pins.Single());
            BtcAttestStore.SaveWithdrawal(row);
            (other.State, other.Pins[0].Dead) = (VaultWithdrawalState.Void, true);
            BtcAttestStore.SaveWithdrawal(other);
            var (coin, was) = (Coin(vault.First[1]), Coin(vault.First[1]));
            coin.PinnedToRef = row.Ref;
            BtcAttestStore.SaveCoin(coin, was);

            await MineAndReport(SpendOf(vault.First.Take(1)));
            Assert.Equal(vault.First.Take(1), Waiting());
            var paidAt = await MineAndReport(BtcTx.Parse(row.Pins[1].TxHex, Network.Main));
            Assert.Equal((VaultWithdrawalState.Settled, row.Pins[1].Txid), (Row(request, vault.Uid).State, Row(request, vault.Uid).SettledTxid));
            BtcWithdrawals.CloseTurnUnitsForTests = null;
            await Apply(Tip + 1);
            Assert.Empty(Waiting());
            Assert.Equal(VaultWithdrawalState.Settled, Row(request, vault.Uid).State);

            await Reorganise(paidAt - 1);
            Assert.Equal(VaultWithdrawalState.Pinned, Row(request, vault.Uid).State);
            await MineAndReport(SpendOf(vault.First.Skip(1)));
            Assert.Equal(VaultWithdrawalState.Void, Row(request, vault.Uid).State);
            Assert.Equal(AmountOn(1), await Spendable(vault.Uid, _holder));
        }

        /// <summary>An exit drawn on two vaults: while the part whose coin was spent waits, the other is paid and the exit stays open; closed in its turn, the part is fixed again and paid.</summary>
        [Fact]
        public async Task AnExitOnTwoVaults_StaysOpenWhileAPartOfItWaits_AndIsCompleteOnceThatPartIsPaidAgain()
        {
            using var rules = ClosesInTurns(inTurns: true, units: 0);
            BtcAttestRules.ExitReopenBurialBlocksOverride = 2;
            try
            {
                await Start();
                var (one, two) = (await CreateVault(Tip + 1, keyHolders: Signers), await CreateVault(Tip + 2, keyHolders: Signers));
                await MineAndReport(Pay(null, (one.Script, 500_000), (one.Script, 500_000), (two.Script, 500_000)));
                var locks = new[] { (Id: await Lock(one.Uid, 0.004M), one.Uid), (Id: await Lock(two.Uid, 0.003M), two.Uid) };
                var burn = NewBurn();
                await Mine(SignedBy(Caster, Caster.Address, TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC, new
                {
                    Function = "VBTCBridgeExitToBTC()", ContractUID = one.Uid, LockId = locks[0].Id, Amount = 0.007M, AmountSats = 700_000L, TotalAmount = 0.007M, TotalAmountSats = 700_000L,
                    BtcDestination = BtcDest, BaseBurnTxHash = burn,
                    Allocations = new List<PoolUnlockAllocation> { new() { LockId = locks[0].Id, SmartContractUID = one.Uid, UnlockAmount = 0.004M }, new() { LockId = locks[1].Id, SmartContractUID = two.Uid, UnlockAmount = 0.003M } },
                }, free: true));
                var pins = new[] { Part(burn, one.Uid).Pins.Single(), Part(burn, two.Uid).Pins.Single() };
                await MineAndReport(SpendOf(pins[0].Inputs));
                await MineAndReport(BtcTx.Parse(pins[1].TxHex, Network.Main));
                Assert.Equal((VaultWithdrawalState.Pinned, VaultWithdrawalState.Settled), (Part(burn, one.Uid).State, Part(burn, two.Uid).State));
                Assert.False(VBTCBridgeBtcExitState.GetByBurnHash(burn)!.IsComplete);

                BtcWithdrawals.CloseTurnUnitsForTests = null;
                await Apply(Tip + 1);
                Assert.Equal(VaultWithdrawalState.Waiting, Part(burn, one.Uid).State);
                Assert.False(VBTCBridgeBtcExitState.GetByBurnHash(burn)!.IsComplete);
                _btc.MineEmpty(6);
                await MineAndReport(Pay(two.Script, 100_000));
                for (var block = 0; block < BtcAttestRules.TakeRetryBlocks && Part(burn, one.Uid).State == VaultWithdrawalState.Waiting; block++) await Apply(Tip + 1);
                var again = Part(burn, one.Uid);
                Assert.Equal(VaultWithdrawalState.Pinned, again.State);
                Assert.Empty(again.Pins.Last().Inputs.Intersect(pins[0].Inputs));
                await MineAndReport(BtcTx.Parse(again.Pins.Last().TxHex, Network.Main));
                Assert.True(VBTCBridgeBtcExitState.GetByBurnHash(burn)!.IsComplete);
                Assert.Empty(Waiting());
            }
            finally { BtcAttestRules.ExitReopenBurialBlocksOverride = null; }
        }

        /// <summary>
        /// A payment signed at a raise the chain no longer has takes a withdrawal's coins while closings wait. The withdrawal is held for it in that very
        /// block, and its key holders' word settles it, before its turn or after.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task APaymentTheChainNeverFixed_IsBookedForItsWithdrawal_WhetherItsTurnHasComeOrNot(bool bookedFirst)
        {
            using var node = new Settling(Signers);
            var (vault, request, _, payment) = await ARaiseARewindRemoved(2 * 3_600);
            await node.HoldersSigned(vault, request, payment);
            using var rules = ClosesInTurns(inTurns: true, units: 0);
            var holder = await Spendable(vault, _holder);
            await MineAndReport(payment);
            var until = Tip + BtcAttestRules.HeldForBookingBlocks;
            if (!bookedFirst)
            {
                BtcWithdrawals.CloseTurnUnitsForTests = null;
                await MineStoredEmpty();
            }
            var row = Row(request, vault);
            Assert.Equal((VaultWithdrawalState.Held, IdOf(payment), until), (row.State, row.HeldForTxid, row.HeldUntilVfxHeight!.Value));
            await TheCarryBooks(node);
            PaidBy(payment, request, vault);
            BtcWithdrawals.CloseTurnUnitsForTests = null;
            await Apply(Tip + 1);
            PaidBy(payment, request, vault);
            Assert.Empty(Waiting());
            Assert.Equal(holder, await Spendable(vault, _holder));
        }

        private static async Task MineStoredEmpty()
        {
            await Apply(Tip + 1);
            VerifiedXCore.Data.BlockchainData.GetBlocks().Insert(AppliedBlocks.Last());
        }

        /// <summary>
        /// Random spends and payments of many withdrawals' coins, some reports of several transactions at once: closed a few a block, the vaults, their holders and
        /// every withdrawal are left as when each report's block closes them all, and each payment is settled in its report's block.
        /// </summary>
        [Theory]
        [InlineData(1, false)]
        [InlineData(2, false)]
        [InlineData(3, false)]
        [InlineData(4, true)]                                                                                    // held for a booking, not closed
        [InlineData(5, true)]
        [InlineData(6, true, 1)]                                                                                 // but for one a block, at their turn
        [InlineData(7, true, 0)]
        public async Task RandomSpendsAndPayments_EndAsWhenEachBlockClosesThemAll(int seed, bool heldForBookings, int? atOnce = null)
        {
            using var rules = ClosesInTurns(inTurns: true, units: null);
            using var bookings = Bookings(heldForBookings);
            await Start();
            async Task<string> Run(long? units)
            {
                var rng = new Random(seed);
                BtcWithdrawals.CloseTurnUnitsForTests = units;
                BtcWithdrawals.MostHeldAtOnceForTests = units == null ? null : atOnce;
                BtcWithdrawals.ReportOpenRows.FixedReadTogetherForTests = units != null && seed % 2 == 0;
                var vaults = new List<Fixed>();
                for (var v = 0; v < 3; v++) vaults.Add(await FixedOnCoinsOfTheirOwn(3 + rng.Next(5), 1 + rng.Next(2)));
                var open = vaults.SelectMany(v => v.Requests.Select((_, i) => (Vault: v, At: i))).OrderBy(_ => rng.Next()).ToList();
                var most = 0;
                while (open.Count > 0)
                {
                    var txs = new List<BtcTx>();
                    var paid = new List<(Fixed Vault, int At)>();
                    for (var t = 1 + rng.Next(3); t > 0 && open.Count > 0; t--)
                    {
                        var taken = open.Take(rng.Next(3) == 0 ? 1 : 1 + rng.Next(6)).ToList();
                        open.RemoveRange(0, taken.Count);
                        if (taken.Count == 1)
                        {
                            paid.Add(taken[0]);
                            txs.Add(BtcTx.Parse(Row(taken[0].Vault.Requests[taken[0].At], taken[0].Vault.Uid).Pins.Single().TxHex, Network.Main));
                        }
                        else txs.Add(SpendOf(taken.SelectMany(x => rng.Next(3) == 0 ? Row(x.Vault.Requests[x.At], x.Vault.Uid).Pins.Single().Inputs : new List<string> { x.Vault.First[x.At] })));
                    }
                    await MineAndReport(txs.ToArray());
                    Assert.All(paid, x => Assert.Equal(VaultWithdrawalState.Settled, Row(x.Vault.Requests[x.At], x.Vault.Uid).State));
                    if (heldForBookings && (units == null || atOnce == null)) Assert.All(vaults.SelectMany(v => v.Requests.Select(r => Row(r, v.Uid))).Where(r => r.Pins.Single().Inputs.Any(c => Coin(c).Status == VaultCoinStatus.Spent)),
                        r => Assert.True(r.State is VaultWithdrawalState.Settled or VaultWithdrawalState.Held, $"{r.State}"));
                    most = Math.Max(most, Waiting().Count);
                    for (var b = rng.Next(3); b > 0; b--) await Apply(Tip + 1);
                }
                Assert.Equal(units == null, most == 0);
                while (Waiting().Count > 0) await Apply(Tip + 1);
                var left = "";
                foreach (var vault in vaults)
                {
                    Assert.DoesNotContain(VaultWithdrawalState.Pinned, StatesOf(vault));
                    left += await Left(vault) + "\n\n";
                }
                return left;
            }
            Assert.Equal(await Run(null), await Run(1));
        }

        /// <summary>
        /// Random histories of spends, payments, exits and Bitcoin rewinds, closed a few a block: a node that applies the blocks again, and one
        /// restarted, restored from snapshots and holding its rows in another order now and then, hold the same after every block. At the end no
        /// withdrawal is left on a spent coin.
        /// </summary>
        [Theory]
        [InlineData(1, false)]
        [InlineData(2, false)]
        [InlineData(3, false)]
        [InlineData(4, true)]                                                                                    // held for a booking, not closed
        [InlineData(5, true)]
        [InlineData(6, true, 1)]                                                                                 // but for one a block, at their turn
        [InlineData(8, true, 0)]
        public async Task TwoNodes_CloseTheSameWithdrawalsInTheSameBlocks_HoweverLittleTheSecondKnows(int seed, bool heldForBookings, int? atOnce = null)
        {
            var prior = SettingsNow();
            using var rules = ClosesInTurns(inTurns: true, units: 2 * OneClose);
            BtcWithdrawals.MostHeldAtOnceForTests = atOnce;
            using var bookings = Bookings(heldForBookings);
            BtcAttestRules.ExitReopenBurialBlocksOverride = 2;
            try
            {
                await Start();
                if (VerifiedXCore.Data.BlockchainData.GetBlockByHeight(0) == null)
                    VerifiedXCore.Data.BlockData.GetBlocks().Insert(new VerifiedXCore.Models.Block { Height = 0, Hash = "genesis-" + Guid.NewGuid().ToString("N"), Transactions = new List<VfxTx>() });
                await BeginRecording();
                var rng = new Random(seed);
                var vaults = new List<string>();
                for (var v = 0; v < 3; v++)
                {
                    var vault = await FixedOnCoinsOfTheirOwn(3 + rng.Next(4), 1 + rng.Next(2));
                    vaults.Add(vault.Uid);
                    await Mine(Exit(NewBurn(), await Lock(vault.Uid, 0.001M), vault.Uid, 0.001M));
                }
                long last = 0;
                var (waited, rewinds) = (0, 0);
                for (var step = 0; step < 16; step++)
                {
                    var kind = rng.Next(100);
                    var held = vaults.SelectMany(v => BtcAttestStore.CoinsOf(v)).Where(c => c.Status == VaultCoinStatus.Pinned).OrderBy(c => c.ValueSats).ThenBy(c => c.CreatedInHeight).ThenBy(c => c.Outpoint, StringComparer.Ordinal).ToList();
                    if (kind < 45 && held.Count > 0)
                        last = await MineAndReport(SpendOf(held.OrderBy(_ => rng.Next()).Take(1 + rng.Next(6)).Select(c => c.Outpoint)));
                    else if (kind < 60 && held.Count > 0)
                        last = await MineAndReport(BtcTx.Parse(BtcAttestStore.Withdrawal(held[rng.Next(held.Count)].PinnedToRef!)!.Pins.Last(p => !p.Dead).TxHex, Network.Main));
                    else if (kind < 75 && last > 0)
                    {
                        await Reorganise(last - 1);
                        (last, rewinds) = (0, rewinds + 1);
                    }
                    else await Apply(Tip + 1);
                    waited = Math.Max(waited, Waiting().Count);
                }
                Assert.True(waited > 0, "nothing waited for its turn");
                for (var block = 0; block < 30 && Waiting().Count > 0; block++) await Apply(Tip + 1);
                Assert.Empty(Waiting());
                Assert.Equal(heldForBookings, vaults.SelectMany(v => BtcAttestStore.WithdrawalsOf(v, VaultWithdrawalState.Held)).Any());
                Assert.All(vaults.SelectMany(v => BtcAttestStore.WithdrawalsOf(v, VaultWithdrawalState.Held)), r => Assert.Null(r.CoinsToFree));
                foreach (var row in vaults.SelectMany(v => BtcAttestStore.WithdrawalsOf(v, VaultWithdrawalState.Pinned)))
                    Assert.Contains(row.Pins, p => !p.Dead && p.Inputs.All(c => Coin(c).Status == VaultCoinStatus.Pinned));

                var blocks = RecordedBlocks!;
                RecordedBlocks = null;
                Func<Task<string>> nothing = () => Task.FromResult("");
                var plain = await ApplyAgain(blocks, RecordedTipBefore, nothing, null);
                var unlike = FirstDifference(blocks, RecordedStates, plain.States);
                Assert.True(unlike == null, $"seed {seed}: applied again, the blocks do not leave what they did in the run that made them, at {unlike}");
                BtcWithdrawals.ReportOpenRows.FixedReadTogetherForTests = true;                                                // and what it reads of holders it reads another way
                var little = await ApplyAgain(blocks, RecordedTipBefore, nothing, new Random(seed));
                var found = FirstDifference(blocks, plain.AfterEach, little.AfterEach);
                Assert.True(found == null, $"seed {seed}: the node that knows little differs at {found}\n  its steps: {string.Join("; ", little.Steps)}");
            }
            finally
            {
                RecordedBlocks = null;
                BtcAttestRules.ExitReopenBurialBlocksOverride = null;
                Use(prior);
            }
        }

        /// <summary>
        /// The holder's withdrawal on two coins of a vault, and another withdrawal or exit part of the same amount to the same address, written with the
        /// first one's transaction in place of its own and as a holder of the first one's coins: what a Bitcoin and a VFX rewind can leave.
        /// </summary>
        private async Task<(string Vault, VfxTx First, string Second, string Txid)> TwoOfOneTransaction(bool exit)
        {
            var vault = await CreateVault(Tip + 1, keyHolders: Signers);
            await MineAndReport(Pay(null, Enumerable.Range(0, 4).Select(_ => (vault.Script, OneCoin)).ToArray()));
            await Mine(Transfer(vault.Uid, AmountOn(2) * (exit ? 1 : 2)));
            var lockId = exit ? await Lock(vault.Uid, AmountOn(2)) : "";
            var first = await Mine(RequestTx(vault.Uid, AmountOn(2)));
            string second;
            if (exit)
            {
                var burn = NewBurn();
                await Mine(Exit(burn, lockId, vault.Uid, AmountOn(2)));
                second = Part(burn, vault.Uid).Ref;
            }
            else second = Row(await Mine(RequestTx(vault.Uid, AmountOn(2))), vault.Uid).Ref;
            var (its, other) = (Row(first, vault.Uid).Pins.Single(), BtcAttestStore.Withdrawal(second)!);
            Assert.Equal((2, 2, 0), (its.Inputs.Count, other.Pins.Single().Inputs.Count, its.Inputs.Intersect(other.Pins.Single().Inputs).Count()));
            void Hold(IEnumerable<string> outpoints, Action<VaultCoinRow> change)
            {
                foreach (var outpoint in outpoints)
                {
                    var (coin, was) = (Coin(outpoint), Coin(outpoint));
                    change(coin);
                    BtcAttestStore.SaveCoin(coin, was);
                }
            }
            Hold(other.Pins.Single().Inputs, c => (c.Status, c.PinnedToRef) = (VaultCoinStatus.Unspent, null));
            Hold(its.Inputs, c => c.AlsoPinnedTo = new List<string> { second });
            other.Pins = Row(first, vault.Uid).Pins;
            BtcAttestStore.SaveWithdrawal(other);
            return (vault.Uid, first, second, its.Txid);
        }
    }
}
