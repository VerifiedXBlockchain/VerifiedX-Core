using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;
using VfxBlock = VerifiedXCore.Models.Block;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The bookings that arrive at a node are judged by the withdrawal rows of their vault: those waiting, fixed and held. What the checks of them keep of
    /// those rows between them goes by the vault, and is what a read then would give; beside a block that writes the vault, what it gave before.
    /// </summary>
    public partial class VaultReadsOncePerPassTests
    {
        /// <summary>The check of transactions that arrive, on a thread that has no part in what the test does itself, and the withdrawal rows it read.</summary>
        private sealed class ArrivingBookings : IDisposable
        {
            private readonly NodeThread _node = new();
            private readonly long _vree = Globals.VreeActivationHeight;
            public ArrivingBookings() => Globals.VreeActivationHeight = 1;

            public (string Said, long Rows) Judge(VfxTx tx) => Counted(async () =>
            {
                var (ok, why) = await TransactionValidatorService.VerifyTX(tx);
                return $"{ok} {why}";
            });

            /// <summary>The same with nothing kept.</summary>
            public string Afresh(VfxTx tx)
            {
                VaultFigureReads.OffForTests = true;
                try { return Judge(tx).Said; }
                finally { VaultFigureReads.OffForTests = false; }
            }

            public (T Said, long Rows) Admitted<T>(Func<T> read) => Counted(() =>
            {
                using var admission = VaultFigureReads.Open(admission: true);
                return Task.FromResult(read());
            });

            public T Plainly<T>(Func<T> read) => _node.Run(() => Task.FromResult(read()));

            private (T Said, long Rows) Counted<T>(Func<Task<T>> work) => _node.Run(async () =>
            {
                var before = CountedAttestStore.WithdrawalsReadHere;
                var said = await work();
                return (said, CountedAttestStore.WithdrawalsReadHere - before);
            });

            public void Dispose()
            {
                Globals.VreeActivationHeight = _vree;
                VaultFigureReads.NotedForTests = null;
                BtcWithdrawals.AdmissionRows.DroppedForTests = null;
                _node.Dispose();
            }
        }

        private const int OfEachState = 40;

        /// <summary>Waiting, fixed and held withdrawals to the address the bookings' payments pay, each asking for less than they pay.</summary>
        private void RowsOfEveryState(string uid, int each = OfEachState)
        {
            using var write = StateWriteContext.WritingAt(Tip);
            var states = new[] { VaultWithdrawalState.Waiting, VaultWithdrawalState.Pinned, VaultWithdrawalState.Held };
            for (var n = 0; n < states.Length * each; n++)
            {
                var row = HeldRequest(uid, n, DestinationHex, 9_000, 1.ToString("x64"));
                row.State = states[n % states.Length];
                BtcAttestStore.SaveWithdrawal(row);
            }
        }

        /// <summary>
        /// A block with a hundred requests on the bookings' vault and a hundred on another one: the vault's rows are read once before it and once after it,
        /// whatever arrives meanwhile. A block that writes other vaults only, and one that is refused, have nothing read again.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task BookingsBesideBlocks_ReadTheVaultsRowsOnceForEachBlockThatWritesThem(bool ofPaid)
        {
            const int few = 4; // the booked request's own row, and the one the payment is found to be owed to
            var rows = ofPaid ? 4 * OfEachState : OfEachState; // the held ones by themselves, and all open ones at the address the payment pays
            using var heights = new BookingHeights();
            await Start();
            var (uid, _, books) = await PaymentsToBook(1, ofPaid);
            var (other, _, _) = await PaymentsToBook(1, ofPaid: false);
            RowsOfEveryState(uid);
            var booking = books.Single();
            using var counts = CountedAttestStore.Install();
            using var arriving = new ArrivingBookings();

            var before = arriving.Judge(booking);
            Assert.InRange(before.Rows, rows, rows + few);
            Assert.InRange(arriving.Judge(booking).Rows, 0, few);

            var requests = Enumerable.Range(0, 200).Select(i => Request(i % 2 == 0 ? uid : other, 10_000, 2)).ToArray();
            var asked = new List<(string Said, long Rows)>(); // looked at after the block: its steps catch what is thrown in them
            var written = 0;
            VaultFigureReads.NotedForTests = _ => { if (written++ % 20 == 0) asked.Add(arriving.Judge(booking)); };
            var (taken, why) = await InPeerBlock(NewKey(), requests);
            VaultFigureReads.NotedForTests = null;
            Assert.True(taken, why);
            for (var i = 0; i < requests.Length; i++) Assert.NotNull(BtcAttestStore.Withdrawal(BtcWithdrawals.RefOf(requests[i].Hash, i % 2 == 0 ? uid : other)));
            Assert.InRange(asked.Count, 10, int.MaxValue);
            Assert.All(asked, a => Assert.InRange(a.Rows, 0, few));
            Assert.All(asked, a => Assert.Equal(before.Said, a.Said));

            var after = arriving.Judge(booking);
            Assert.InRange(after.Rows, rows, rows + requests.Length / 2 + few); // the block's own requests are the vault's now
            Assert.Equal(arriving.Afresh(booking), after.Said);
            Assert.InRange(arriving.Judge(booking).Rows, 0, few);

            (taken, why) = await InPeerBlock(NewKey(), Request(other, 10_000, 2));
            Assert.True(taken, why);
            Assert.InRange(arriving.Judge(booking).Rows, 0, few); // at the next height
            Assert.Equal(arriving.Afresh(booking), arriving.Judge(booking).Said);

            var worthNothing = Request(uid, 10_000, 2);
            worthNothing.Signature = Request(uid, 10_000, 2).Signature;
            var figures = VaultFigureReads.ReadsForTests;
            Assert.False((await InPeerBlock(NewKey(), worthNothing)).Taken);
            Assert.InRange(arriving.Judge(booking).Rows, 0, few);
            Assert.Equal(figures, VaultFigureReads.ReadsForTests);
        }

        /// <summary>Several bookings of one vault that arrive at once have its rows read once for all of them; one for another vault does not wait for that.</summary>
        [Fact]
        public async Task BookingsThatArriveAtOnce_TakeOneReadingOfTheirVaultsRows()
        {
            const int each = 400;
            using var heights = new BookingHeights();
            await Start();
            var (uid, _, books) = await PaymentsToBook(1, ofPaid: true);
            RowsOfEveryState(uid, each);
            using var counts = CountedAttestStore.Install();
            var threads = Enumerable.Range(0, 6).Select(_ => new ArrivingBookings()).ToArray();
            try
            {
                using var go = new ManualResetEventSlim();
                var checks = threads.Select(t => Task.Run(() => { go.Wait(); return t.Judge(books[0]); })).ToArray();
                go.Set();
                var said = await Task.WhenAll(checks);
                Assert.Single(said.Select(s => s.Said).Distinct());
                Assert.InRange(said.Sum(s => s.Rows), 4 * each, 4 * each + 4 * threads.Length); // the held ones twice, as for one booking
            }
            finally { foreach (var thread in threads.Reverse()) thread.Dispose(); }
        }

        /// <summary>
        /// Bookings on several vaults in turn, whose rows together are more than are kept of vaults nobody asks for: each vault's are read once. With four
        /// times as many the one asked for longest ago makes room, and after some blocks each that was not asked for meanwhile.
        /// </summary>
        [Fact]
        public async Task BookingsOnSeveralVaultsInTurn_ReadTheRowsOfEachOnce()
        {
            const int few = 4;
            using var heights = new BookingHeights();
            await Start();
            var books = new List<VfxTx>();
            for (var n = 0; n < 4; n++)
            {
                var (uid, _, booked) = await PaymentsToBook(1, ofPaid: true);
                RowsOfEveryState(uid);
                books.Add(booked.Single());
            }
            using var counts = CountedAttestStore.Install();
            using var arriving = new ArrivingBookings();
            var said = arriving.Judge(books[0]);
            Assert.InRange(said.Rows, 4 * OfEachState, 4 * OfEachState + few);
            var each = (int)BtcWithdrawals.AdmissionRows.KeptForTests.Units; // more than its rows
            BtcWithdrawals.AdmissionRows.MostKept = 2 * each;
            foreach (var booking in books.Skip(1)) Assert.InRange(arriving.Judge(booking).Rows, 4 * OfEachState, 4 * OfEachState + few);
            for (var round = 0; round < 3; round++)
                foreach (var booking in books) Assert.InRange(arriving.Judge(booking).Rows, 0, few);
            Assert.Equal(said.Said, arriving.Judge(books[0]).Said);
            Assert.InRange(BtcWithdrawals.AdmissionRows.KeptForTests.Units, 3 * each + 1, 5 * each);

            BtcWithdrawals.AdmissionRows.MostKept = 3 * each / 4; // four times that holds three of them
            Assert.InRange(arriving.Judge(books[3]).Rows, 0, few); // makes room: the second was asked for longest ago
            Assert.InRange(BtcWithdrawals.AdmissionRows.KeptForTests.Units, 1, 3 * each);
            Assert.InRange(arriving.Judge(books[0]).Rows, 0, few);
            Assert.InRange(arriving.Judge(books[1]).Rows, 3 * OfEachState, 4 * OfEachState + few);

            BtcWithdrawals.AdmissionRows.MostKept = 2 * each;
            foreach (var booking in books) arriving.Judge(booking);
            using (new TipLater(BtcWithdrawals.AdmissionRows.KeptForBlocks + 1))
            {
                arriving.Judge(books[2]);
                Assert.InRange(BtcWithdrawals.AdmissionRows.KeptForTests.Units, each, 2 * each);
            }
        }

        private sealed class TipLater : IDisposable
        {
            private readonly VerifiedXCore.Models.Block _tip = Globals.LastBlock;
            public TipLater(long blocks) => Globals.LastBlock = new VerifiedXCore.Models.Block { Height = _tip.Height + blocks, Timestamp = _tip.Timestamp, Hash = _tip.Hash };
            public void Dispose() => Globals.LastBlock = _tip;
        }

        /// <summary>
        /// With room for the rows of one vault only, those of the others go. What their held withdrawals wait for stays, so none of them is read again
        /// for the next booking, whichever vault's it is.
        /// </summary>
        [Fact]
        public async Task BookingsOfMoreVaultsThanThereIsRoomFor_StillReadEachVaultsHeldRowsOnce()
        {
            using var heights = new BookingHeights();
            await Start();
            var vaults = Enumerable.Range(0, 5).Select(n => $"vault{n}").ToArray();
            using (StateWriteContext.WritingAt(Tip))
                foreach (var uid in vaults)
                {
                    for (var n = 0; n < 50; n++) BtcAttestStore.SaveWithdrawal(HeldRequest(uid, n, BookingAddress(n % 5), 15_000, 1.ToString("x64")));
                    BtcAttestStore.SavePayment(BookingPayment(uid, 7, 100, Tip, (BookingAddress(3), 14_000)));
                }
            BtcWithdrawals.AdmissionRows.MostKept = 15; // four times that while they are asked for
            using var counts = CountedAttestStore.Install();
            using var arriving = new ArrivingBookings();
            (string, long) Asked(string uid) => arriving.Admitted(() => Text(BtcWithdrawals.FullAwaited(uid, Tip + 1, null)));
            foreach (var uid in vaults)
            {
                var (said, read) = Asked(uid);
                Assert.Equal(50, read);
                Assert.Equal(arriving.Plainly(() => Text(BtcWithdrawals.FullAwaited(uid, Tip + 1, null))), said);
                Assert.InRange(BtcWithdrawals.AdmissionRows.KeptForTests.Units, 51, 60);
            }
            for (var round = 0; round < 3; round++)
                foreach (var uid in vaults) Assert.Equal(0, Asked(uid).Item2);
            // With room for what three wait for, those least recently asked for are read again.
            BtcWithdrawals.AdmissionRows.MostKept = 14;
            using (StateWriteContext.WritingAt(Tip)) BtcAttestStore.SavePayment(BookingPayment(vaults[0], 7, 100, Tip, (BookingAddress(3), 14_000)));
            Assert.Equal(50, Asked(vaults[0]).Item2);
            Assert.Equal((56, 3), BtcWithdrawals.AdmissionRows.KeptForTests);
            Assert.Equal(new long[] { 0, 0, 50 }, new[] { 3, 4, 1 }.Select(n => Asked(vaults[n]).Item2));
        }

        /// <summary>
        /// A booking is taken beside a block as the vault was before it. Neither this node's next block nor another's takes it from there once it is no longer
        /// good, and the next that arrives is refused.
        /// </summary>
        [Fact]
        public async Task ABookingTakenBesideABlock_IsJudgedAgainBeforeItGoesIntoOne()
        {
            using var heights = new BookingHeights();
            await Start();
            var (uid, _, books) = await PaymentsToBook(1, ofPaid: true);
            using (StateWriteContext.WritingAt(Tip)) BtcAttestStore.SaveWithdrawal(HeldRequest(uid, 1, DestinationHex, 15_000, 1.ToString("x64")));
            using var arriving = new ArrivingBookings();
            Assert.StartsWith("True", arriving.Judge(books[0]).Said);
            var asked = new List<string>();
            // The block has written a second withdrawal the vault holds, and then closes the one that is owed the payment.
            VaultFigureReads.NotedForTests = null;
            StateData.BlockStartStepForTests = _ =>
            {
                BtcAttestStore.SaveWithdrawal(HeldRequest(uid, 2, DestinationHex, 9_000, 1.ToString("x64")));
                asked.Add(arriving.Judge(books[0]).Said);
                var row = BtcAttestStore.Withdrawal($"{1:x8}|{uid}")!;
                row.State = VaultWithdrawalState.Void;
                BtcAttestStore.SaveWithdrawal(row);
                asked.Add(arriving.Judge(books[0]).Said);
            };
            try { Assert.True((await InPeerBlock(NewKey())).Taken); }
            finally { StateData.BlockStartStepForTests = null; }
            Assert.Equal(2, asked.Count);
            Assert.StartsWith("True", asked[0]);
            Assert.StartsWith("False", asked[1]); // the row itself is looked at again before the booking is taken
            books[0].TransactionRating = VerifiedXCore.Models.TransactionRating.A;
            TransactionData.GetPool().InsertSafe(books[0]);
            try { Assert.Empty(await TransactionData.ProcessTxPool()); }
            finally { TransactionData.GetPool().DeleteAll(); }
            Assert.False((await InPeerBlock(NewKey(), books[0])).Taken);
            Assert.StartsWith("False", arriving.Judge(books[0]).Said);
        }

        /// <summary>An admission that asks at the moment a write lets go what was kept, on another thread, reads what was written, and the next ones what it read.</summary>
        [Fact]
        public async Task AskedAsAWriteLetsGoWhatWasKept_AnAdmissionReadsWhatWasWritten()
        {
            using var heights = new BookingHeights();
            await Start();
            var uid = (await CreateVault(Tip + 1, keyHolders: Signers)).Uid;
            using var write = StateWriteContext.WritingAt(Tip);
            VaultPaymentRow Paying(int number, long sats) => BookingPayment(uid, number, 1, Tip, (BookingAddress(1), sats));
            for (var n = 1; n <= 3; n++) BtcAttestStore.SaveWithdrawal(HeldRequest(uid, n, BookingAddress(1), 20_000, 1.ToString("x64")));
            var payment = Paying(1, 19_000);
            BtcAttestStore.SavePayment(payment);
            using var arriving = new ArrivingBookings();
            using var plain = new ArrivingBookings();
            string Said() => Text(BtcWithdrawals.FullAwaited(uid, Tip + 1, null)); // one height: asked at an earlier one too, the payments are read from the store again
            var asked = 0;
            BtcWithdrawals.AdmissionRows.DroppedForTests = () => { asked++; arriving.Admitted(Said); };
            void After(string what, Action write, bool changes = true)
            {
                var before = plain.Plainly(Said);
                Assert.Equal(before, arriving.Admitted(Said).Said);
                asked = 0;
                write();
                Assert.True(asked > 0, what);
                var now = plain.Plainly(Said);
                if (changes) Assert.NotEqual(before, now);
                Assert.Equal((what, now), (what, arriving.Admitted(Said).Said));
            }

            After("claimed", () => { payment.ClaimedByRef = "taken"; BtcAttestStore.SavePayment(payment); });
            After("no longer claimed", () => { payment.ClaimedByRef = null; BtcAttestStore.SavePayment(payment); });
            After("dropped", () => { payment.Dropped = true; BtcAttestStore.SavePayment(payment); });
            After("not dropped", () => { payment.Dropped = false; BtcAttestStore.SavePayment(payment); });
            After("another payment", () => BtcAttestStore.SavePayment(Paying(2, 19_000)));
            After("the same one of another amount", () => BtcAttestStore.SavePayment(Paying(2, 400)));
            After("a withdrawal", () => BtcAttestStore.SaveWithdrawal(HeldRequest(uid, 4, BookingAddress(1), 20_000, 1.ToString("x64"))));
            After("two together", () => BtcAttestStore.SaveWithdrawals(new[] { 5, 6 }.Select(n => HeldRequest(uid, n, BookingAddress(1), 20_000, 1.ToString("x64"))).ToList(), null));
            After("taken back", () =>
            {
                Assert.True(BtcAttestStore.Db.BeginTrans());
                BtcAttestStore.SavePayment(Paying(3, 19_000));
                DbContext.Rollback("test", "take the write back");
            }, changes: false);
            After("a key at the address", () => BtcAttestStore.SaveScript(new VaultDepositScriptRow { ScriptHex = BookingAddress(1), SmartContractUID = uid, CreatedAtVfxHeight = Tip, Generation = 9 }));
        }

        /// <summary>
        /// Rows, payments, keys and places of coins of two vaults are written in any order: singly, by another flow, by blocks, taken back, beside readers, and with the
        /// vaults put back to a kept state. After every write what an admission says is what a read then gives, and beside a block's what it said before the block.
        /// With every second seed another admission asks each time a write lets go what was kept.
        /// </summary>
        [Theory]
        [InlineData(1, 50_000)]
        [InlineData(2, 50_000)]
        [InlineData(3, 12)]
        [InlineData(4, 50_000)]
        public async Task WhatAdmissionsKeepOfVaults_IsAsReadNow_AndBesideABlockAsBeforeIt(int seed, int mostKept)
        {
            using var heights = new BookingHeights();
            await Start();
            (BtcWithdrawals.PayoutRows.MostKept, BtcWithdrawals.AdmissionRows.MostKept, BtcWithdrawals.PayoutRows.LookUpsBeforeWhole) = (mostKept, mostKept, seed % 2 == 0 ? 1 : 16);
            var draw = new Random(seed);
            T One<T>(params T[] of) => of[draw.Next(of.Length)];
            var vaults = new List<string>();
            for (var i = 0; i < 2; i++)
            {
                // It holds less than it owes, so a row's share of that decides what pays it.
                var vault = await CreateVault(Tip + 1, keyHolders: Signers);
                await MineAndReport(Pay(vault.Script, 200_000_000));
                await ValidThenApply(Tip + 1, TransferTo(vault.Uid, 1.5M, Signers[0]));
                var coin = BtcAttestStore.FreeCoinsOf(vault.Uid).Single(c => c.ValueSats == 200_000_000);
                await MineAndReport(Spending(coin, (Elsewhere(), 100_000_000L), (vault.Script, 99_999_000L)));
                vaults.Add(vault.Uid);
            }
            var addresses = Enumerable.Range(1, 3).Select(BookingAddress).ToArray();
            var settled = vaults.ToDictionary(uid => uid, uid => new VaultWithdrawalRow { Ref = "settled|" + uid, SmartContractUID = uid, State = VaultWithdrawalState.Settled });
            var made = 0;
            var tight = mostKept < 1_000;

            string CoinOf(string uid) => $"{100 * vaults.IndexOf(uid) + draw.Next(6):x64}:0";
            List<VaultPaymentRow> PaymentsOf(string uid) => BtcAttestStore.PaymentsOfSeenSince(uid, 0).Where(p => p.BitcoinHeight < 5).OrderBy(p => p.Txid, StringComparer.Ordinal).ToList();

            // A transaction pays the same whenever it is seen, and whichever vault it is kept for.
            VaultPaymentRow Paying(string uid, int number)
            {
                var its = new Random(100 * seed + number);
                var sats = new[] { 400L, 12_000L, 18_900L, 19_000L, 25_000L };
                return BookingPayment(uid, number, draw.Next(5), Tip, Enumerable.Range(0, 1 + its.Next(3)).Select(_ => (addresses[its.Next(addresses.Length)], sats[its.Next(sats.Length)])).ToArray());
            }

            // Whether it wrote anything of the vault's rows.
            bool WriteOf(string uid)
            {
                switch (draw.Next(12))
                {
                    case < 5:
                    {
                        var known = BtcAttestStore.Db.GetCollection<VaultWithdrawalRow>(BtcAttestStore.Withdrawals).Find(r => r.SmartContractUID == uid).Where(r => r.Ref.StartsWith("r")).OrderBy(r => r.Ref, StringComparer.Ordinal).ToArray();
                        var row = known.Length > 12 || known.Length > 3 && draw.Next(2) == 0 ? One(known) : new VaultWithdrawalRow
                        {
                            Ref = $"r{draw.Next(1 << 16):x4}-{made++}|{uid}", SmartContractUID = uid, RequestHash = made.ToString("x64"), Requester = Signers[0].Address, DestinationScriptHex = One(addresses),
                            AmountSats = One(20_000L, 20_300L, 26_000L), ShortfallShareSats = One(0L, 700L, 5_000L), MinPayoutShareSats = One(0L, 0L, 12_000L), RequestVfxHeight = Tip - draw.Next(4), FeeRate = 10,
                            Pins = Enumerable.Range(0, draw.Next(2)).Select(_ => new VaultPin { Txid = draw.Next().ToString("x64"), Inputs = new() { CoinOf(uid) }, DestinationSats = 1_000, TxHex = "00" }).ToList(),
                        };
                        row.State = One(VaultWithdrawalState.Waiting, VaultWithdrawalState.Pinned, VaultWithdrawalState.Held, VaultWithdrawalState.Held, VaultWithdrawalState.Held, VaultWithdrawalState.Settled);
                        if (row.State == VaultWithdrawalState.Held) (row.HeldForTxid, row.HeldUntilVfxHeight) = (draw.Next(8).ToString("x64"), Tip + 100);
                        if (draw.Next(3) == 0) BtcAttestStore.SaveWithdrawals(new[] { row, HeldRequest(uid, 1, One(addresses), 20_000, 1.ToString("x64")) }, null);
                        else BtcAttestStore.SaveWithdrawal(row);
                        break;
                    }
                    case < 9:
                    {
                        var kept = PaymentsOf(uid);
                        var payment = kept.Count > 6 || kept.Count > 0 && draw.Next(2) == 0 ? One(kept.ToArray())
                            : Paying(uid, draw.Next(8));
                        if (draw.Next(2) == 0) payment.ClaimedByRef = payment.ClaimedByRef == null ? "taken" : null;
                        else if (draw.Next(3) == 0) payment.Dropped = !payment.Dropped;
                        BtcAttestStore.SavePayment(payment);
                        break;
                    }
                    case 9:
                    {
                        var waiting = BtcAttestStore.WithdrawalsOf(uid, VaultWithdrawalState.Waiting);
                        foreach (var row in waiting) (row.WaitingReason, row.ShortfallShareSats) = ("waits " + draw.Next(), One(0L, 700L, 5_000L));
                        if (waiting.Count == 0) return false;
                        BtcAttestStore.SaveWaitingReasons(waiting, null);
                        break;
                    }
                    case 10:
                    {
                        // A coin some of the withdrawals are fixed on waits for its turn, or no longer does.
                        var outpoint = CoinOf(uid);
                        var was = BtcAttestStore.Coin(outpoint);
                        if (was == null) BtcAttestStore.SaveCoin(new VaultCoinRow { SmartContractUID = uid, Outpoint = outpoint, ScriptHex = BtcAttestStore.ScriptRowForVault(uid)!.ScriptHex, ValueSats = 1_000, CreatedInHeight = 1, Status = VaultCoinStatus.Spent, SpentByTxid = 5.ToString("x64") }, null);
                        BtcAttestStore.SavePlacesToClose(new[] { outpoint }, was?.HoldersToClose == null ? 10 + draw.Next(100) : null);
                        break;
                    }
                    default:
                        BtcAttestStore.SaveScript(BtcAttestStore.ScriptRowForVault(uid)!);
                        break;
                }
                return true;
            }

            using var counts = CountedAttestStore.Install();
            using var arriving = new ArrivingBookings();
            using var plain = new ArrivingBookings();
            using var another = new ArrivingBookings();
            string AwaitedAt(string uid, long height) => Text(BtcWithdrawals.FullAwaited(uid, height, null));
            string Owed(string uid) => string.Join("\n", PaymentsOf(uid).Select(p => Text(BtcWithdrawals.OwedInstead(settled[uid], p, Tip + 1, null))));
            string Awaited(string uid) => $"{AwaitedAt(uid, Tip)} / {AwaitedAt(uid, Tip + 1)}";
            var (compared, beside, owedNow, owedAsBefore, waited, keyed) = (0, 0, 0, 0, 0, 0);
            void AsReadNow()
            {
                foreach (var uid in vaults)
                {
                    Assert.Equal(plain.Plainly(() => Awaited(uid)), arriving.Admitted(() => Awaited(uid)).Said);
                    Assert.Equal(plain.Plainly(() => Owed(uid)), arriving.Admitted(() => Owed(uid)).Said);
                    compared++;
                    if (plain.Plainly(() => BtcWithdrawals.FullAwaited(uid, Tip + 1, null).Payments.Count) > 0) waited++;
                }
            }

            void ABlock()
            {
                var expected = vaults.ToDictionary(uid => uid, uid => (string?)arriving.Admitted(() => Awaited(uid)).Said);
                var owed = vaults.ToDictionary(uid => uid, uid => arriving.Admitted(() => Owed(uid)).Said);
                using (VaultFigureReads.ForABlocksWrites())
                {
                    if (draw.Next(2) == 0 && WriteOf(vaults[0]))
                    {
                        var last = expected.ToDictionary(e => e.Key, e => e.Value!.Split(" / ")[1]);
                        Globals.LastBlock = new VfxBlock { Height = Tip + 1, Hash = $"next-{made++}", Timestamp = TimeUtil.GetTime() }; // the block is the tip while it is applied
                        expected[vaults[0]] = $"{last[vaults[0]]} / {last[vaults[0]]}";
                        expected[vaults[1]] = plain.Plainly(() => Awaited(vaults[1])); // not written yet: as it is
                    }
                    for (var writes = 1 + draw.Next(5); writes > 0; writes--)
                    {
                        var uid = One(vaults.ToArray());
                        if (draw.Next(5) > 0) WriteOf(uid);
                        else
                        {
                            var wrote = another.Plainly(() => { using var at = StateWriteContext.WritingAt(Tip); return WriteOf(uid); });
                            if (wrote) expected[uid] = null; // no write of the block: it counts at once
                        }
                        foreach (var asked in vaults)
                        {
                            var said = arriving.Admitted(() => Awaited(asked)).Said;
                            var asItIs = plain.Plainly(() => Awaited(asked));
                            expected[asked] ??= asItIs;
                            if (said != expected[asked])
                            {
                                Assert.True(tight && said == asItIs, $"{said}, before the block {expected[asked]}, now {asItIs}");
                                expected[asked] = said; // its rows had to make room for another vault's, and were read again
                            }
                            // Whom a payment is owed to is looked at in the store before it is said: as before the block, or as it is.
                            var (now, says) = (plain.Plainly(() => Owed(asked)), arriving.Admitted(() => Owed(asked)).Said);
                            beside++;
                            if (says == now) owedNow++; else owedAsBefore++;
                        }
                    }
                }
            }

            void TakenBack()
            {
                Assert.True(BtcAttestStore.Db.BeginTrans());
                var asks = BtcWithdrawals.AdmissionRows.DroppedForTests;
                BtcWithdrawals.AdmissionRows.DroppedForTests = null; // another thread would keep the rows as they were before
                foreach (var uid in vaults) WriteOf(uid);
                foreach (var uid in vaults) Assert.Equal(Awaited(uid), Within(() => Awaited(uid))); // this thread sees its own
                BtcWithdrawals.AdmissionRows.DroppedForTests = asks;
                DbContext.Rollback("test", "take the writes back");
            }
            void AskedAsItGoes() { foreach (var uid in vaults) arriving.Admitted(() => AwaitedAt(uid, Tip + 1)); }
            T Within<T>(Func<T> read) { using var admission = VaultFigureReads.Open(admission: true); return read(); }

            void Refused()
            {
                foreach (var uid in vaults) arriving.Admitted(() => Awaited(uid));
                DbContext.Rollback("test", "a block is refused");
                foreach (var uid in vaults)
                {
                    var read = arriving.Admitted(() => Awaited(uid)).Rows;
                    if (!tight) Assert.Equal(0, read);
                }
            }

            void BesideReaders()
            {
                using var stop = new CancellationTokenSource();
                var readers = vaults.Select(uid => Task.Run(() =>
                {
                    var asked = 0;
                    while (!stop.IsCancellationRequested) { Within(() => Awaited(uid)); asked++; }
                    return asked;
                })).ToArray();
                try { for (var writes = 0; writes < 12; writes++) WriteOf(One(vaults.ToArray())); }
                finally { stop.Cancel(); }
                Assert.All(Task.WhenAll(readers).GetAwaiter().GetResult(), asked => Assert.True(asked >= 0));
            }

            using (StateWriteContext.WritingAt(Tip))
            {
                for (var n = 0; n < 30; n++) WriteOf(vaults[n % 2]);
                AsReadNow();
                if (seed % 2 == 0) BtcWithdrawals.AdmissionRows.DroppedForTests = AskedAsItGoes;
                for (var step = 0; step < 45; step++)
                {
                    switch (draw.Next(12))
                    {
                        case < 4: WriteOf(One(vaults.ToArray())); break;
                        case < 5: another.Plainly(() => { using var at = StateWriteContext.WritingAt(Tip); WriteOf(vaults[0]); return 0; }); break;
                        case < 9: ABlock(); break;
                        case 9: TakenBack(); break;
                        case 10: Refused(); break;
                        default: BesideReaders(); break;
                    }
                    AsReadNow();
                }
            }
            await StateSnapshotService.UpdateCycleAsync(Tip);
            var slot = StateSnapshotService.GetSlots().First(x => x.Height == Tip);
            using (StateWriteContext.WritingAt(Tip)) for (var n = 0; n < 10; n++) WriteOf(vaults[n % 2]);
            AsReadNow();
            BlockRollbackUtility.WipeChainDerivedState();
            Assert.True(StateSnapshotService.RestoreSlotToLive(slot.SlotId));
            AsReadNow();
            // A new key of each vault, at the address most of what it holds is to be paid to: nothing is paid to it any more.
            var ofAKey = new HashSet<string>();
            using (StateWriteContext.WritingAt(Tip))
                foreach (var uid in vaults)
                {
                    var most = BtcAttestStore.WithdrawalsOf(uid, VaultWithdrawalState.Held).GroupBy(row => row.DestinationScriptHex).Where(at => !ofAKey.Contains(at.Key)).MaxBy(at => at.Count())!.Key;
                    ofAKey.Add(most); // an address is one vault's
                    var before = arriving.Admitted(() => Awaited(uid)).Said;
                    BtcAttestStore.SaveScript(new VaultDepositScriptRow { ScriptHex = most, SmartContractUID = uid, CreatedAtVfxHeight = Tip, Generation = 9 });
                    AsReadNow();
                    if (arriving.Admitted(() => Awaited(uid)).Said != before) keyed++;
                }
            Assert.InRange(keyed, tight ? 0 : 1, 2);
            Assert.True(compared > 80 && waited > 5 && beside > 30, $"{compared} comparisons, {waited} of vaults that wait for a payment, {beside} beside a block");
            Assert.True(owedNow > 0 && (tight || owedAsBefore > 0), $"{owedNow} as they were, {owedAsBefore} as before the block");
        }
    }
}
