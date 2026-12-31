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

        /// <summary>
        /// Two vaults whose held withdrawals fill the room for kept rows between them, asked for in turns: each is read once. A held one stands among the held and the open ones, and was
        /// counted for both, so half as many as there is room for put one another out at every booking.
        /// </summary>
        [Fact]
        public async Task HeldWithdrawalsOfTwoVaultsInTurns_AreKeptOnceEach()
        {
            const int held = 200;
            using var heights = new BookingHeights();
            await Start();
            var vaults = new List<(VaultWithdrawalRow Settled, VaultPaymentRow Payment)>();
            for (var v = 0; v < 2; v++)
            {
                var uid = (await CreateVault(Tip + 1, keyHolders: Signers)).Uid;
                var payment = BookingPayment(uid, 100 + v, 100, Tip, (DestinationHex, 14_000));
                using (StateWriteContext.WritingAt(Tip))
                {
                    BtcAttestStore.SavePayment(payment);
                    for (var n = 0; n < held; n++) BtcAttestStore.SaveWithdrawal(HeldRequest(uid, n, DestinationHex, 15_000, 1.ToString("x64")));
                }
                vaults.Add((new VaultWithdrawalRow { Ref = "settled|" + uid, SmartContractUID = uid, State = VaultWithdrawalState.Settled }, payment));
            }
            BtcWithdrawals.PayoutRows.MostKept = 3 * held;
            using var counts = CountedAttestStore.Install();
            using var operation = VaultFigureReads.Open();
            var reads = new List<long>();
            foreach (var v in new[] { 0, 1, 0, 1, 0 })
            {
                counts.Reset();
                var (settled, payment) = vaults[v];
                Assert.Equal(held, BtcWithdrawals.PayoutRows.HeldOf(settled.SmartContractUID, Tip + 1, null).Count);
                Assert.Equal($"{0:x8}|{settled.SmartContractUID}", BtcWithdrawals.OwedInstead(settled, payment, Tip + 1, null)?.Ref);
                reads.Add(counts.Documents(BtcAttestStore.Withdrawals));
            }
            Assert.All(reads.Take(2), n => Assert.InRange(n, 2 * held, 2 * held + 10));
            Assert.All(reads.Skip(2), n => Assert.InRange(n, 0, 10));
            Assert.InRange(VaultFigureReads.PayoutRows!.Units, 2 * held, 3 * held);
        }

        /// <summary>A row read in short says of a waiting or held withdrawal what the whole row says, for all that judging a payment reads; any other is the whole row.</summary>
        [Fact]
        public async Task ARowInShort_IsAsTheWholeRow()
        {
            await Start();
            var draw = new Random(20261231);
            T One<T>(params T[] of) => of[draw.Next(of.Length)];
            var db = BtcAttestStore.Db;
            var documents = db.GetCollection(BtcAttestStore.Withdrawals);
            for (var n = 0; n < 400; n++)
            {
                var row = new VaultWithdrawalRow
                {
                    Ref = $"{n:x8}|uid", SmartContractUID = One("uid", "UID:1", ""), RequestHash = One("hash", ""), Requester = One("who", ""), DestinationScriptHex = One("0014ab", "0014AB", ""),
                    AmountSats = One(0L, 1L, 20_000L, 5_000_000_000L), FeeRate = 3, RequestVfxHeight = draw.Next(9), State = One(Enum.GetValues<VaultWithdrawalState>()), IsBridgeExit = One(true, false),
                    IsSweep = One(true, false), ShortfallShareSats = One(0L, 7L), MinPayoutShareSats = One(0L, 9L, long.MaxValue), HeldForTxid = One(null, "", "txid"),
                    ShareGivenBackOnLocks = One(null, new List<PoolUnlockAllocation>(), new() { new() { LockId = One("lock", ""), UnlockAmount = 0.00000123M, SmartContractUID = One("uid", "") }, new() }),
                    Pins = One(new List<VaultPin>(), new() { new() { Txid = "t", Inputs = new() { "a:0", "b:1" }, Dead = One(true, false), DestinationSats = 5 } }),
                };
                db.GetCollection<VaultWithdrawalRow>(BtcAttestStore.Withdrawals).Upsert(row);
                var document = documents.FindById(row.Ref);
                // One written by a release that did not know a field yet.
                if (draw.Next(3) == 0)
                {
                    foreach (var field in new[] { "ShortfallShareSats", "MinPayoutShareSats", "ShareGivenBackOnLocks", "HeldForTxid", "IsBridgeExit", "IsSweep" }.Where(_ => draw.Next(2) == 0)) document.Remove(field);
                    documents.Update(document);
                }
                var whole = db.GetCollection<VaultWithdrawalRow>(BtcAttestStore.Withdrawals).FindById(row.Ref);
                var inShort = BtcAttestStore.InShort(documents.FindById(row.Ref), db);
                if (whole.State is not (VaultWithdrawalState.Waiting or VaultWithdrawalState.Held))
                {
                    Assert.Equal(Text(whole), Text(inShort));
                    continue;
                }
                Assert.Null(inShort.Pins); // so it cannot be saved
                foreach (var property in typeof(VaultWithdrawalRow).GetProperties().Where(p => p.CanWrite))
                {
                    var (is_, short_) = (Newtonsoft.Json.JsonConvert.SerializeObject(property.GetValue(whole)), Newtonsoft.Json.JsonConvert.SerializeObject(property.GetValue(inShort)));
                    if (property.Name == nameof(row.ShareGivenBackOnLocks) && whole.ShareGivenBackOnLocks is not { Count: > 0 }) Assert.Null(inShort.ShareGivenBackOnLocks);
                    else if (ReadInShort.Contains(property.Name)) Assert.True(is_ == short_, $"{property.Name}: {is_} whole, {short_} in short");
                }
            }
        }

        private static readonly HashSet<string> ReadInShort = new()
        {
            "Ref", "SmartContractUID", "DestinationScriptHex", "AmountSats", "ShortfallShareSats", "MinPayoutShareSats", "RequestVfxHeight", "IsBridgeExit", "IsSweep", "State", "HeldForTxid", "ShareGivenBackOnLocks",
        };

        /// <summary>
        /// Withdrawals at an address that has become the vault's own key are paid by nothing, however well a payment's change fits their amounts. One of them says so for all of them, and the
        /// one a payment is owed to is as when each is asked.
        /// </summary>
        [Fact]
        public async Task WithdrawalsAtTheVaultsOwnKey_AreNotAskedOneByOne()
        {
            const int waiting = 300;
            using var heights = new BookingHeights();
            var own = Globals.WithdrawalOwnScriptAttributionHeight;
            Globals.WithdrawalOwnScriptAttributionHeight = 1;
            try
            {
                await Start();
                var vault = await CreateVault(Tip + 1, keyHolders: Signers);
                var (uid, change) = (vault.Uid, vault.Script.ToHex());
                await MineAndReport(Pay(vault.Script, 200_000_000));
                using (StateWriteContext.WritingAt(Tip))
                    for (var n = 0; n <= waiting; n++)
                    {
                        var row = HeldRequest(uid, n, n < waiting ? change : DestinationHex, n < waiting ? 10_600 : 15_000, "");
                        (row.State, row.HeldForTxid, row.HeldUntilVfxHeight, row.Pins, row.RequestVfxHeight) = (VaultWithdrawalState.Waiting, null, null, new(), n < waiting ? 4 : 5);
                        BtcAttestStore.SaveWithdrawal(row);
                    }
                var payment = BookingPayment(uid, 9, 100, Tip, (DestinationHex, 14_000), (change, 9_500));
                BtcAttestStore.SavePayment(payment);
                var settled = new VaultWithdrawalRow { Ref = "settled|" + uid, SmartContractUID = uid, State = VaultWithdrawalState.Settled };
                using var operation = VaultFigureReads.Open();
                for (var again = 0; again < 3; again++)
                {
                    var before = BtcWithdrawals.PayoutRows.OwedRowsForTests;
                    var owed = BtcWithdrawals.OwedInstead(settled, payment, Tip + 1, null);
                    Assert.Equal($"{waiting:x8}|{uid}", owed?.Ref);
                    Assert.Equal(Text(OwedByReadingAll(uid, payment, Tip + 1)), Text(owed));
                    Assert.InRange(BtcWithdrawals.PayoutRows.OwedRowsForTests - before, 1, 5);
                }
            }
            finally { Globals.WithdrawalOwnScriptAttributionHeight = own; }
        }
    }
}
