using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LiteDB;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Data;
using VerifiedXCore.Services;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>A block's apply goes on with the withdrawal rows its own check has read, a held one is kept once, and each is read in short.</summary>
    public partial class VaultReadsOncePerPassTests
    {
        /// <summary>
        /// A vault with <paramref name="held"/> withdrawals held for a booking at the address its payments pay, and bookings of payments that were signed for a withdrawal paid already: each is
        /// owed to one of the last <paramref name="bookings"/> of them, the others ask for less than it pays.
        /// </summary>
        private async Task<(string Uid, VfxTx[] Books, string Taker)> BookingsOwedToHeld(int held, int bookings)
        {
            var vault = await CreateVault(Tip + 1, keyHolders: Signers);
            var uid = vault.Uid;
            await OwnerBalanceHeld(uid, vault.Script);
            await MineAndReport(Pay(null, Enumerable.Range(0, 2 * bookings).Select(_ => (vault.Script, 20_000L)).ToArray()));
            var paid = Enumerable.Range(0, bookings).Select(_ => Request(uid, 15_000, 10)).ToArray();
            await ValidThenApply(Next(retry: false), paid);
            foreach (var request in paid)
            {
                await MineAndReport(NBitcoin.Transaction.Parse(Row(request, uid).Pins.Single().TxHex, NBitcoin.Network.Main));
                Assert.Equal(VaultWithdrawalState.Settled, Row(request, uid).State);
            }
            var payments = BtcAttestStore.FreeCoinsOf(uid).Where(c => c.ValueSats == 20_000).Take(bookings).Select(coin => Spending(coin, (Destination, 14_000L), (vault.Script, 5_000L))).ToArray();
            await MineAndReport(payments);
            var books = payments.Select((payment, i) =>
            {
                var txid = payment.GetHash().ToString();
                var message = BtcPaymentBookingAttest.Message(uid, txid, paid[i].Hash);
                return BtcPaymentBooking.Create(paid[i], uid, txid, Signers.Take(3).OrderBy(v => v.Address, StringComparer.Ordinal).Select(v => new BtcPaymentBooking.Attestation
                {
                    ValidatorAddress = v.Address, Signature = SignatureService.CreateSignature(message, v.Key, v.Pub),
                }), onChain: true);
            }).ToArray();
            var taker = BookingPayment(uid, 1, 100, Tip, (DestinationHex, 14_000));
            using (StateWriteContext.WritingAt(Tip))
            {
                BtcAttestStore.SavePayment(taker);
                for (var n = 0; n < held; n++) SaveHeld(HeldRequest(uid, n, DestinationHex, n < held - bookings ? 9_000 : 15_000, taker.Txid));
            }
            return (uid, books, taker.Txid);
        }

        private static void SaveHeld(VaultWithdrawalRow row)
        {
            BtcAttestStore.SaveWithdrawal(row);
            Assert.True(VBTCWithdrawalRequest.Save(new VBTCWithdrawalRequest
            {
                RequestorAddress = row.Requester, OriginalRequestTime = 1, OriginalSignature = row.RequestHash, OriginalUniqueId = row.RequestHash, Timestamp = 1,
                SmartContractUID = row.SmartContractUID, Amount = row.AmountSats / 100_000_000M, BTCDestination = BtcDest, FeeRate = 10, TransactionHash = row.RequestHash,
                Status = VBTCWithdrawalStatus.Requested,
            }, true));
        }

        /// <summary>Keeps a node from copying its state in the background: the copy reads every withdrawal beside those that are counted.</summary>
        private sealed class NoCopyOfTheState : IDisposable
        {
            private readonly LiteDatabase? _was = DbContext.DB_Snapshot;
            public NoCopyOfTheState()
            {
                StateSnapshotService.RebuildCopy?.Wait(TimeSpan.FromSeconds(30));
                DbContext.DB_Snapshot = null!;
            }
            public void Dispose() => DbContext.DB_Snapshot = _was!;
        }

        private string[] SettledHere(string uid) =>
            BtcAttestStore.WithdrawalsOf(uid, VaultWithdrawalState.Settled).Where(r => r.Requester == Signers[1].Address).Select(r => r.Ref).OrderBy(r => r, StringComparer.Ordinal).ToArray();

        /// <summary>
        /// A peer's block reads a vault's held withdrawals for its check; its apply goes on with them. It reads them anew after another check: of the same block for its maker or a caster,
        /// or of a block that was refused.
        /// </summary>
        [Theory]
        [InlineData("alone")]
        [InlineData("after a caster's check")]
        [InlineData("after a refused block")]
        public async Task ABlocksApply_GoesOnWithTheRowsItsOwnCheckRead(string how)
        {
            const int bookings = 3, few = 20, many = 120;
            using var heights = new BookingHeights();
            var limits = BudgetHeights();
            try
            {
                await Start();
                BudgetFrom(true);
                async Task<long> With(int held)
                {
                    var (uid, books, _) = await BookingsOwedToHeld(held, bookings);
                    while ((Tip + 1) % BtcAttestRules.TakeRetryBlocks == 0) await Apply(Tip + 1);
                    KeptPaymentsCache.ForgetAll();
                    using var alone = new NoCopyOfTheState();
                    using var counts = CountedAttestStore.Install();
                    if (how == "after a caster's check")
                    {
                        using var node = new ANodeAtTheTip();
                        Assert.True(await BlockValidatorService.ValidateBlockForTask(AsServed(NextBlockOf(NewKey(), books)), false));
                    }
                    if (how == "after a refused block") Assert.False((await InPeerBlock(NewKey(), books.Append(books[0]).ToArray())).Taken);
                    Assert.Empty(SettledHere(uid));
                    counts.Reset();
                    var (taken, why) = await InPeerBlock(NewKey(), books);
                    Assert.True(taken, why);
                    Assert.Equal(Enumerable.Range(held - bookings, bookings).Select(n => $"{n:x8}|{uid}"), SettledHere(uid));
                    return counts.Documents(BtcAttestStore.Withdrawals);
                }
                var first = await With(few);
                var second = await With(many);
                // Those held for a booking and those open at the address, once; and the start of the block looks once.
                Assert.InRange(second - first, 2 * (many - few), 3 * (many - few));
            }
            finally { RestoreBudgetHeights(limits); }
        }

        /// <summary>A block at a height that tries waiting withdrawals again, with bookings: who is paid and what is counted for the block are the same when its apply reads the rows for itself.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ABlockPaysAndCountsTheSame_WithTheRowsOfItsCheckAndWithoutThem(bool atRetry)
        {
            const int bookings = 3, held = 40;
            using var heights = new BookingHeights();
            var limits = BudgetHeights();
            try
            {
                await Start();
                BudgetFrom(true);
                async Task<(string Paid, string Counted, long Read)> With(bool handedOver)
                {
                    var (uid, books, _) = await BookingsOwedToHeld(held, bookings);
                    for (var n = 0; n < 5; n++) await Apply(Tip + 1, Request(uid, 9_000 + n, 10)); // less than any payment pays
                    while ((Tip + 1) % BtcAttestRules.TakeRetryBlocks == 0 != atRetry) await Apply(Tip + 1);
                    KeptPaymentsCache.ForgetAll();
                    using var alone = new NoCopyOfTheState();
                    using var counts = CountedAttestStore.Install();
                    BtcWithdrawals.PayoutRows.HandOverOffForTests = !handedOver;
                    var counted = "";
                    StateData.ApplyStepForTests = _ => counted = $"{BtcWithdrawals.PinTablesForTests}";
                    try
                    {
                        counts.Reset();
                        var (taken, why) = await InPeerBlock(NewKey(), books);
                        Assert.True(taken, why);
                    }
                    finally { (BtcWithdrawals.PayoutRows.HandOverOffForTests, StateData.ApplyStepForTests) = (false, null); }
                    Assert.NotEqual("", counted);
                    var read = counts.Documents(BtcAttestStore.Withdrawals);
                    var rows = Enum.GetValues<VaultWithdrawalState>().SelectMany(s => BtcAttestStore.WithdrawalsOf(uid, s)).Where(r => r.Requester == Signers[1].Address)
                        .OrderBy(r => r.Ref, StringComparer.Ordinal).Select(r => $"{r.Ref[..8]} {r.State} {r.AmountSats} {r.HeldForTxid != null}");
                    return (string.Join("\n", rows), counted, read);
                }
                var (own, handed) = (await With(false), await With(true));
                Assert.Equal(own.Paid, handed.Paid);
                Assert.Equal(own.Counted, handed.Counted);
                Assert.Equal(bookings, handed.Paid.Split('\n').Count(r => r.Contains(" Settled ")));
                Assert.True(handed.Read < own.Read, $"{handed.Read} rows read with those of the check, {own.Read} without");
            }
            finally { RestoreBudgetHeights(limits); }
        }

        /// <summary>What was written between a block's check and its apply counts in the apply, whoever wrote it: here an equal withdrawal that is older, and so is paid first.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ARowWrittenBetweenACheckAndItsApply_IsSeenByTheApply(bool byAnother)
        {
            const int held = 20;
            using var heights = new BookingHeights();
            var limits = BudgetHeights();
            try
            {
                await Start();
                BudgetFrom(true);
                var (uid, books, taker) = await BookingsOwedToHeld(held, 1);
                while ((Tip + 1) % BtcAttestRules.TakeRetryBlocks == 0) await Apply(Tip + 1);
                var older = HeldRequest(uid, 5_000, DestinationHex, 15_000, taker);
                older.RequestVfxHeight = 4;
                void Write() { using var at = StateWriteContext.WritingAt(Tip + 1); SaveHeld(older); }
                var written = 0;
                StateData.ApplyStepForTests = _ =>
                {
                    if (written++ > 0) return;
                    if (!byAnother) { Write(); return; }
                    Task other;
                    using (ExecutionContext.SuppressFlow()) other = Task.Run(Write);
                    other.GetAwaiter().GetResult();
                };
                try
                {
                    var (taken, why) = await InPeerBlock(NewKey(), books);
                    Assert.True(taken, why);
                }
                finally { StateData.ApplyStepForTests = null; }
                Assert.Equal(1, written);
                Assert.Equal(new[] { older.Ref }, SettledHere(uid));
            }
            finally { RestoreBudgetHeights(limits); }
        }
    }
}
