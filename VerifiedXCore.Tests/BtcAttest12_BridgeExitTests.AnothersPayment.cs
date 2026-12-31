using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// An exit or a withdrawal settled by an equal one's payment while that one is not on the chain, or was refunded. When its own payment confirms, its booking writes
    /// down whose that is, and the other one is booked with it: whoever was paid is charged, and the vault's owner carries nothing.
    /// </summary>
    public partial class BtcAttest12_BridgeExitTests
    {
        /// <summary>What is held since a rewind was held long ago: too long for a request to go back by itself.</summary>
        private static void HeldForLong()
        {
            var held = (LiteDB.ILiteCollection<SignedRequestCarry.Carried>)typeof(SignedRequestCarry).GetMethod("Coll", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.Invoke(null, null)!;
            foreach (var row in held.FindAll().ToList()) { row.HeldAt -= 30 * 86400; held.Update(row); }
        }

        /// <summary>Four passes of the validators' own upkeep, each booking they send mined. The versions of those bookings, in order.</summary>
        private async Task<List<int>> TheValidatorsBook(Func<Task>? afterTheFirst = null)
        {
            var versions = new List<int>();
            for (var pass = 0; pass < 4; pass++)
            {
                StoreBlocks();
                await SignedRequestCarry.ResubmitDueAsync();
                foreach (var booking in TransactionData.GetPool().FindAll().ToList().Where(t => t.TransactionType == TransactionType.VBTC_V2_PAYMENT_BOOKED))
                {
                    var (ok, why) = await Verify(booking, Tip + 1);
                    Assert.True(ok, why);
                    await Mine(booking);
                    versions.Add(JObject.Parse(booking.Data).Value<int>("V"));
                }
                TransactionData.GetPool().DeleteAll();
                if (pass == 0 && afterTheFirst != null) await afterTheFirst();
            }
            return versions;
        }

        /// <summary>It is written down, once each, whom the payment was signed for; it settles nothing, and the row another's payment settled is as it was.</summary>
        private static void OnlyNoted(VaultWithdrawalRow before, string payment, params (string Txid, string Ref)[] signedFor)
        {
            var kept = BtcAttestStore.Payment(payment, before.SmartContractUID)!;
            Assert.Null(kept.ClaimedByRef);
            Assert.Equal(signedFor, kept.SignedFor!.Select(s => (s.Txid, s.Ref)));
            Assert.Equal(JsonConvert.SerializeObject(before), JsonConvert.SerializeObject(BtcAttestStore.Withdrawal(before.Ref)));
        }

        /// <summary>Others hold every coin of the vault, so that a request mined now waits until it is refunded.</summary>
        private async Task RefundedForWantOfCoins(VfxTx request, string vault)
        {
            foreach (var coin in BtcAttestStore.CoinsOf(vault).Where(c => c.Status == VaultCoinStatus.Unspent).OrderBy(c => c.ValueSats).ToList())
                if (Math.Min(coin.ValueSats - 5_000, (long)(await Spendable(vault, Minter) * 100_000_000M)) is > 10_000 and var sats) await Mine(Request(vault, sats / 100_000_000M));
            await Mine(request);
            Assert.Equal(VaultWithdrawalState.Waiting, WithdrawalRow(request, vault).State);
            await AdvanceTo(Looks(Tip + 400));
            Assert.Equal(VaultWithdrawalState.Expired, WithdrawalRow(request, vault).State);
        }

        /// <summary>An exit that <paramref name="request"/>'s payment settled while the request is not on the chain, and the exit's own payment, not confirmed yet.</summary>
        private async Task<(string Vault, string Burn, VfxTx Request, VaultPin Exits, VaultPin Withdrawals, NBitcoin.Transaction Paid, long Bitcoin)> AnExitPaidByAWithdrawalsPayment(KeyHolders holders)
        {
            var (vault, lockId, burn) = await AHoldersBurn(keyHolders: Signers);
            var script = NBitcoin.Script.FromHex(BtcAttestStore.ScriptRowForVault(vault)!.ScriptHex);
            await Deposit(script, 1_000_000);
            await Mine(Transfer(vault, 0.004M));
            var exit = HoldersExit(burn, (lockId, vault, 0.004M));
            var request = Request(vault, 0.004M, _holder, feeRate: 8);
            VaultPin? exits = null, withdrawals = null;
            await ARestoreRemoves(async () =>
            {
                await Mine(exit);
                await Mine(request);
                (exits, withdrawals) = (Part(burn, vault).Pins.Last(), WithdrawalRow(request, vault).Pins.Last());
                holders.SignedFor(vault, request.Hash, withdrawals);
            });
            holders.Signed(vault, burn, exits!);
            await holders.Answer();
            await Deposit(script, 450_000);
            await Mine(exit);
            Assert.DoesNotContain(Part(burn, vault).Pins, p => p.Txid == exits!.Txid);
            var bitcoin = _btc.Tip;
            var paid = await SignAndConfirm(withdrawals!);
            Assert.Equal(withdrawals!.Txid, Part(burn, vault).SettledTxid);
            return (vault, burn, request, exits!, withdrawals, paid, bitcoin);
        }

        [Theory]
        [InlineData("comes back late", new[] { 3 })]                                                     // the request takes the payment by itself as it is mined
        [InlineData("cannot come back", new[] { 3, 1 })]
        [InlineData("refunded", new[] { 3, 2 })]
        public async Task AnExitSettledByAWithdrawalsPayment_HasTheWithdrawalChargedForItsOwn(string withdrawal, int[] booked)
        {
            using var rules = new ExitRules();
            using var node = new Carrying(this);
            using var holders = new KeyHolders(this);
            var (vault, burn, request, exits, withdrawals, paidW, bitcoin) = await AnExitPaidByAWithdrawalsPayment(holders);
            if (withdrawal == "refunded") await RefundedForWantOfCoins(request, vault);
            Assert.Equal(0.004M, await Spendable(vault, _holder));
            // The owner's own requests that are open count: one lost its coins to the payment and is held, and refunded later.
            async Task<decimal> Owners() => await Spendable(vault, Minter) + new[] { VaultWithdrawalState.Waiting, VaultWithdrawalState.Pinned, VaultWithdrawalState.Held }
                .SelectMany(state => BtcAttestStore.WithdrawalsOf(vault, state)).Where(w => w.Requester == Minter.Address).Sum(w => w.AmountSats) / 100_000_000M;
            var owner = await Owners();
            var paidE = await SignAndConfirm(exits);
            Assert.Null(BtcAttestStore.Payment(exits.Txid, vault)!.ClaimedByRef);
            Assert.True(await Owners() < owner);                                         // it is the owner's to carry until it is booked
            if (withdrawal == "cannot come back") HeldForLong();
            var before = Part(burn, vault);

            var versions = await TheValidatorsBook(async () =>
            {
                OnlyNoted(before, exits.Txid, (exits.Txid, before.Ref));
                Assert.Equal(0.004M, await Spendable(vault, _holder));
                if (withdrawal == "comes back late") await Mine(request);
            });
            Assert.Equal(booked, versions);
            async Task EachPaidOnceAndCharged()
            {
                Assert.Equal((VaultWithdrawalState.Settled, VaultWithdrawalState.Settled), (Part(burn, vault).State, WithdrawalRow(request, vault).State));
                Assert.Equal(new[] { exits.Txid, withdrawals.Txid }.OrderBy(t => t), new[] { Part(burn, vault).SettledTxid!, WithdrawalRow(request, vault).SettledTxid! }.OrderBy(t => t));
                Assert.True(Record(burn).IsComplete);
                Assert.Equal(0M, await Spendable(vault, _holder));
                Assert.Equal(owner, await Owners());
            }
            await EachPaidOnceAndCharged();
            await NothingMoreToBook();

            // Bitcoin drops both, and they confirm again the other way round.
            await Reorganise(bitcoin);
            Assert.Equal((VaultWithdrawalState.Pinned, VaultWithdrawalState.Pinned), (Part(burn, vault).State, WithdrawalRow(request, vault).State));
            await Report(_btc.Mine(paidE));
            await Report(_btc.Mine(paidW));
            await EachPaidOnceAndCharged();
            await NothingMoreToBook();
        }

        /// <summary>
        /// Bitcoin drops both payments after the exit's is written down and before the withdrawal is charged, and they confirm again in either order: the withdrawal is charged
        /// all the same, and another one that was paid out of the change of the exit's payment is paid by that again, not refunded.
        /// </summary>
        [Theory]
        [InlineData("cannot come back", true)]
        [InlineData("cannot come back", false)]
        [InlineData("refunded", true)]
        [InlineData("refunded", false)]
        public async Task AReorganisationAfterThePaymentIsNoted_LeavesEachPaidOnceAndCharged(string withdrawal, bool theExitsFirst)
        {
            using var rules = new ExitRules();
            using var node = new Carrying(this);
            using var holders = new KeyHolders(this);
            var (vault, burn, request, exits, withdrawals, paidW, bitcoin) = await AnExitPaidByAWithdrawalsPayment(holders);
            if (withdrawal == "refunded") await RefundedForWantOfCoins(request, vault);
            var paidE = await SignAndConfirm(exits);
            var before = Part(burn, vault);
            await Mine(ExitBooking(burn, vault, exits.Txid));
            OnlyNoted(before, exits.Txid, (exits.Txid, before.Ref));
            // One more is paid out of the change of the exit's payment: each request takes one of the coins that are free.
            var change = Assert.Single(BtcAttestStore.CoinsOf(vault), c => c.Outpoint.StartsWith(exits.Txid));
            var deposit = await Deposit(NBitcoin.Script.FromHex(BtcAttestStore.ScriptRowForVault(vault)!.ScriptHex), 1_000_000);
            var asked = new List<VfxTx>();
            foreach (var _ in BtcAttestStore.CoinsOf(vault).Where(c => c.Status == VaultCoinStatus.Unspent).ToList()) asked.Add(await Mine(Request(vault, 0.001M)));
            var after = Assert.Single(asked, r => WithdrawalRow(r, vault).Pins.Last().Inputs.SequenceEqual(new[] { change.Outpoint }));
            var afters = WithdrawalRow(after, vault).Pins.Last();
            var paidAfter = await SignAndConfirm(afters);
            Assert.Equal(VaultWithdrawalState.Settled, WithdrawalRow(after, vault).State);

            await Reorganise(bitcoin);
            foreach (var payment in theExitsFirst ? new[] { deposit, paidE, paidW, paidAfter } : new[] { deposit, paidW, paidE, paidAfter }) await Report(_btc.Mine(payment));
            if (withdrawal == "cannot come back") HeldForLong();
            await TheValidatorsBook();
            Assert.Equal((VaultWithdrawalState.Settled, VaultWithdrawalState.Settled), (Part(burn, vault).State, WithdrawalRow(request, vault).State));
            Assert.Equal(new[] { exits.Txid, withdrawals.Txid }.OrderBy(t => t), new[] { Part(burn, vault).SettledTxid!, WithdrawalRow(request, vault).SettledTxid! }.OrderBy(t => t));
            Assert.Equal(0M, await Spendable(vault, _holder));
            Assert.Equal((VaultWithdrawalState.Settled, afters.Txid), (WithdrawalRow(after, vault).State, WithdrawalRow(after, vault).SettledTxid));
            await NothingMoreToBook();
        }

        /// <summary>The chain is rewound once more, behind the block that wrote it down: it is written down again, and the withdrawal is charged.</summary>
        [Fact]
        public async Task ARewindOfTheNote_HasItWrittenDownAgain()
        {
            using var rules = new ExitRules();
            using var node = new Carrying(this);
            using var holders = new KeyHolders(this);
            var (vault, burn, request, exits, _, _, _) = await AnExitPaidByAWithdrawalsPayment(holders);
            await SignAndConfirm(exits);
            StoreBlocks();
            var before = Part(burn, vault);
            await ARestoreRemoves(async () =>
            {
                await Mine(ExitBooking(burn, vault, exits.Txid));
                OnlyNoted(before, exits.Txid, (exits.Txid, before.Ref));
            });
            Assert.Null(BtcAttestStore.Payment(exits.Txid, vault)!.SignedFor);
            HeldForLong();
            Assert.Equal(new[] { 3, 1 }, await TheValidatorsBook());
            Assert.Equal((exits.Txid, 0M), (WithdrawalRow(request, vault).SettledTxid, await Spendable(vault, _holder)));
        }

        /// <summary>The same for two equal withdrawals, where the one that is on the chain was settled by the other's payment.</summary>
        [Theory]
        [InlineData("comes back late")]
        [InlineData("cannot come back")]
        [InlineData("refunded")]
        public async Task AWithdrawalSettledByAnothersPayment_HasTheOtherChargedForItsOwn(string other)
        {
            using var rules = new ExitRules();
            using var node = new Carrying(this);
            using var holders = new KeyHolders(this);
            var (vault, _, _) = await AHoldersBurn(keyHolders: Signers);
            var script = NBitcoin.Script.FromHex(BtcAttestStore.ScriptRowForVault(vault)!.ScriptHex);
            await Deposit(script, 1_000_000);
            await Mine(Transfer(vault, 0.004M));
            var one = Request(vault, 0.004M, feeRate: 9);
            var two = Request(vault, 0.004M, _holder, feeRate: 8);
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
            await Deposit(script, 450_000);
            await Mine(one);
            Assert.DoesNotContain(WithdrawalRow(one, vault).Pins, p => p.Txid == ones!.Txid);
            await SignAndConfirm(twos!);
            Assert.Equal(twos!.Txid, WithdrawalRow(one, vault).SettledTxid);
            if (other == "refunded") await RefundedForWantOfCoins(two, vault);
            Assert.Equal(0.004M, await Spendable(vault, _holder));
            await SignAndConfirm(ones!);
            if (other == "cannot come back") HeldForLong();
            var before = WithdrawalRow(one, vault);
            await TheValidatorsBook(async () =>
            {
                OnlyNoted(before, ones!.Txid, (ones.Txid, before.Ref));
                Assert.Equal(0.004M, await Spendable(vault, _holder));
                if (other == "comes back late") await Mine(two);
            });
            Assert.Equal((twos.Txid, ones!.Txid), (WithdrawalRow(one, vault).SettledTxid, WithdrawalRow(two, vault).SettledTxid));
            Assert.Equal(0M, await Spendable(vault, _holder));
            await NothingMoreToBook();
        }

        /// <summary>The word written down is as good as the key holders', once for each payment, and a requester who no longer holds the amount is not taken below zero.</summary>
        [Fact]
        public async Task AnothersPayment_IsNotedOnce_ByItsHoldersWord_AndNobodyIsTakenBelowZero()
        {
            using var rules = new ExitRules();
            using var node = new Carrying(this);
            using var holders = new KeyHolders(this);
            var (vault, burn, request, exits, withdrawals, _, _) = await AnExitPaidByAWithdrawalsPayment(holders);
            await SignAndConfirm(exits);
            var booking = ExitBooking(burn, vault, exits.Txid);

            // Not by fewer holders than sign, nor on their word for another payment or another debt, nor below the height.
            await RefusedInBlock(ExitBooking(burn, vault, exits.Txid, by: Signers.Take(2)), "");
            await RefusedInBlock(ExitBooking(burn, vault, exits.Txid, signedTxid: withdrawals.Txid), "is not valid");
            await RefusedInBlock(ExitBooking(burn, vault, exits.Txid, signedFor: request.Hash), "is not valid");
            Globals.SignedExitPaymentSettlesHeight = Tip + 2;
            await RefusedInBlock(booking, "");
            Globals.SignedExitPaymentSettlesHeight = 1;

            // Applied twice in one block, it is written down once, and then no more. Its withdrawal is not booked on the word of the exit's holders.
            var before = Part(burn, vault);
            await Apply(Tip + 1, booking, ExitBooking(burn, vault, exits.Txid, by: Signers.Take(4)));
            OnlyNoted(before, exits.Txid, (exits.Txid, before.Ref));
            await RefusedInBlock(booking, "is not valid");
            await RefusedInBlock(ExitBooking(burn, vault, exits.Txid, signedTxid: withdrawals.Txid), "nothing equal to it is open");

            // Its requester spent it meanwhile: refused, and the payment stays made for nothing.
            await Mine(Transfer(vault, 0.0001M, from: _holder, to: Minter));
            HeldForLong();
            Assert.Empty(await TheValidatorsBook());
            Assert.Null(BtcAttestStore.Payment(exits.Txid, vault)!.ClaimedByRef);
            Assert.Equal(0.0039M, await Spendable(vault, _holder));

            // Once they hold it again, it is booked.
            await Mine(Transfer(vault, 0.0001M, to: _holder));
            Assert.Equal(new[] { 1 }, await TheValidatorsBook());
            Assert.Equal((exits.Txid, 0M), (WithdrawalRow(request, vault).SettledTxid, await Spendable(vault, _holder)));
        }

        /// <summary>Three equal ones, each settled by the next one's payment: the first one's own is followed through both to the one nothing was charged for.</summary>
        [Fact]
        public async Task OfThreeEqualOnes_EachIsChargedForOnePayment()
        {
            using var rules = new ExitRules();
            using var node = new Carrying(this);
            using var holders = new KeyHolders(this);
            var (vault, _, _) = await AHoldersBurn(keyHolders: Signers);
            var script = NBitcoin.Script.FromHex(BtcAttestStore.ScriptRowForVault(vault)!.ScriptHex);
            foreach (var _ in new int[2]) await Deposit(script, 1_000_000);
            await Mine(Transfer(vault, 0.004M));
            var requests = new[] { Request(vault, 0.004M, feeRate: 10), Request(vault, 0.004M, feeRate: 9), Request(vault, 0.004M, _holder, feeRate: 8) };
            VaultPin[] signed = null!;
            await ARestoreRemoves(async () =>
            {
                foreach (var request in requests) await Mine(request);
                signed = requests.Select(r => WithdrawalRow(r, vault).Pins.Last()).ToArray();
                foreach (var (request, pin) in requests.Zip(signed)) holders.SignedFor(vault, request.Hash, pin);
            });
            Assert.Equal(3, signed.SelectMany(p => p.Inputs).Distinct().Count());
            await holders.Answer();
            foreach (var _ in new int[2]) await Deposit(script, 450_000);
            await Mine(requests[0]);
            await SignAndConfirm(signed[1]);
            await Mine(requests[1]);
            await SignAndConfirm(signed[2]);
            Assert.Equal((signed[1].Txid, signed[2].Txid), (WithdrawalRow(requests[0], vault).SettledTxid, WithdrawalRow(requests[1], vault).SettledTxid));
            await SignAndConfirm(signed[0]);
            HeldForLong();
            var before = WithdrawalRow(requests[1], vault);
            Assert.Equal(new[] { 2, 2, 1 }, await TheValidatorsBook());
            Assert.Equal(new[] { (signed[0].Txid, WithdrawalRow(requests[0], vault).Ref), (signed[1].Txid, before.Ref) },
                BtcAttestStore.Payment(signed[0].Txid, vault)!.SignedFor!.Select(s => (s.Txid, s.Ref)));
            Assert.Equal(JsonConvert.SerializeObject(before), JsonConvert.SerializeObject(WithdrawalRow(requests[1], vault)));
            Assert.Equal((signed[1].Txid, signed[2].Txid, signed[0].Txid),
                (WithdrawalRow(requests[0], vault).SettledTxid, WithdrawalRow(requests[1], vault).SettledTxid, WithdrawalRow(requests[2], vault).SettledTxid));
            Assert.Equal(0M, await Spendable(vault, _holder));
            await NothingMoreToBook();
        }
    }
}
