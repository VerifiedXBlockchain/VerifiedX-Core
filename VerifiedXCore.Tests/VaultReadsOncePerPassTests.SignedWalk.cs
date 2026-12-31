using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class VaultReadsOncePerPassTests
    {
        private static VaultWithdrawalRow PaidInstead(string uid, string reference, string fixedId, string by, string coin, string text = "") => new()
        {
            Ref = reference, SmartContractUID = uid, State = VaultWithdrawalState.Settled, SettledTxid = by,
            Pins = new()
            {
                new VaultPin { Txid = fixedId, TxHex = text, Inputs = new() { coin } },
                new VaultPin { Txid = by, ByUnfixedPayment = true, Inputs = new() { coin }, DestinationSats = 14_000, FeeSats = 1_000 }
            }
        };

        [Theory]
        [InlineData(100, 99_000)]
        [InlineData(4_000, 0)]
        public async Task ABookingFollowsThePaymentsOnceWithoutTheirTransactions(int count, int bytes)
        {
            using var heights = new BookingHeights();
            await Start();
            var vault = await CreateVault(Tip + 1, keyHolders: Signers);
            var uid = vault.Uid;
            await OwnerBalanceHeld(uid, vault.Script);
            await MineAndReport(Pay(vault.Script, 20_000));
            var coin = BtcAttestStore.FreeCoinsOf(uid).Single();
            var request = Request(uid, 15_000, 10);
            var payment = Spending(coin, (Destination, 14_000L), (vault.Script, 5_000L));
            await MineAndReport(payment);
            var first = payment.GetHash().ToString();
            var text = new string('0', bytes);
            string Id(int i) => i == 0 ? first : i.ToString("x64");
            var rows = Enumerable.Range(0, count).Select(i => PaidInstead(uid, $"row{i}", Id(i), Id(i + 1), coin.Outpoint, text)).ToArray();
            BtcAttestStore.SaveWithdrawals(rows, null);
            var tx = BtcPaymentBooking.Create(request, uid, first, Array.Empty<BtcPaymentBooking.Attestation>());
            Assert.True(BtcPaymentBooking.TryParse(tx.Data, out var booking, out var error), error);
            foreach (var admission in new[] { false, true })
            {
                var before = BtcAttestStore.WithdrawalReadsForTests;
                var links = BtcWithdrawals.SignedLinksReadForTests;
                for (var ask = 0; ask < 3; ask++)
                {
                    using var scope = VaultFigureReads.Open(admission: admission);
                    var refusal = BtcPaymentBooking.Refusal(booking!, Tip + 1, out _, admission: admission);
                    Assert.Contains(Id(count), refusal);
                    Assert.Contains("holders", refusal);
                    Assert.Equal(ask + 1, BtcAttestStore.WithdrawalReadsForTests - before); // only the booked request
                    Assert.Equal(admission ? 2 : count + 1, BtcWithdrawals.SignedLinksReadForTests - links);
                }
                // A new first step on the same payment must be visible to the next reader.
                BtcAttestStore.SaveWithdrawal(rows[0]);
            }

            // The producer's check and the apply ask together about a booking signed for the last payment.
            var message = BtcPaymentBookingAttest.Message(uid, Id(count), request.Hash);
            var signed = BtcPaymentBooking.Create(request, uid, first, Signers.Take(3).Select(v => new BtcPaymentBooking.Attestation
            {
                ValidatorAddress = v.Address,
                Signature = SignatureService.CreateSignature(message, v.Key, v.Pub),
            }));
            var start = BtcWithdrawals.SignedLinksReadForTests;
            var (taken, why) = await InPeerBlock(NewKey(), signed);
            Assert.True(taken, why);
            Assert.Equal(2, BtcWithdrawals.SignedLinksReadForTests - start); // the two ids on the edited row
        }

        [Fact]
        public async Task StartingAtEachPaymentReadsEachStepOnlyOnce()
        {
            using var heights = new BookingHeights();
            await Start();
            const int count = 4000;
            const string vault = "shared";
            string Id(int i) => i.ToString("x64");
            BtcAttestStore.SaveWithdrawals(Enumerable.Range(0, count).Select(i =>
                PaidInstead(vault, $"row{i}", Id(i), Id(i + 1), "coin")).ToArray(), null);
            string End(int i) => BtcWithdrawals.AsSigned(new VaultPaymentRow { SmartContractUID = vault, Txid = Id(i) }, Tip + 1).Txid;
            var before = BtcWithdrawals.SignedLinksReadForTests;
            for (int i = 0; i <= count; i++)
            {
                Assert.Equal(Id(count), End(i));
                Assert.Equal(count + 1, BtcWithdrawals.SignedLinksReadForTests - before); // including the end
            }
            var again = BtcWithdrawals.SignedLinksReadForTests;
            BtcAttestStore.SaveWithdrawal(PaidInstead(vault, "row500", Id(500), Id(count + 1), "other"));
            Assert.Equal(Id(count + 1), End(0));
            Assert.Equal(Id(count), End(501));
            Assert.InRange(BtcWithdrawals.SignedLinksReadForTests - again, 1, 3);
        }

        [Fact]
        public async Task ARecentChainStaysWhenTheOlderOnesMakeRoom()
        {
            using var heights = new BookingHeights();
            await Start();
            const string vault = "few";
            BtcAttestStore.SaveWithdrawals(Enumerable.Range(0, 20).Select(i =>
                PaidInstead(vault, $"r{i}", $"a{i}", $"b{i}", "coin")).ToArray(), null);
            BtcWithdrawals.SignedWalk.CapacityForTests = 9; // three links and their ends
            try
            {
                string End(int i) => BtcWithdrawals.AsSigned(new VaultPaymentRow { SmartContractUID = vault, Txid = $"a{i}" }, Tip + 1).Txid;
                for (int i = 0; i < 20; i++)
                {
                    Assert.Equal($"b{i}", End(i));
                    var before = BtcWithdrawals.SignedLinksReadForTests;
                    Assert.Equal("b0", End(0));
                    Assert.Equal(before, BtcWithdrawals.SignedLinksReadForTests);
                }
                var last = BtcWithdrawals.SignedLinksReadForTests;
                Assert.Equal("b1", End(1));
                Assert.Equal(last + 2, BtcWithdrawals.SignedLinksReadForTests);
            }
            finally { BtcWithdrawals.SignedWalk.CapacityForTests = null; }
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task EachReaderFollowsTheCommittedStepUntilTheWriterEnds(bool commit)
        {
            using var heights = new BookingHeights();
            await Start();
            const string uid = "same";
            var payment = new VaultPaymentRow { SmartContractUID = uid, Txid = "a" };
            BtcAttestStore.SaveWithdrawal(PaidInstead(uid, "row", "a", "b", "before"));
            using var other = new ArrivingBookings();
            string Ask() => BtcWithdrawals.AsSigned(payment, Tip + 1).Txid;
            Assert.Equal("b", other.Admitted(Ask).Said);
            var db = BtcAttestStore.Db;
            Assert.True(db.BeginTrans());
            string? asItEnded = null;
            try
            {
                BtcAttestStore.SaveWithdrawal(PaidInstead(uid, "row", "a", "c", "after"));
                Assert.Equal("c", Ask());
                var reads = BtcWithdrawals.SignedLinksReadForTests;
                Assert.Equal("b", other.Admitted(Ask).Said);
                Assert.Equal(reads, BtcWithdrawals.SignedLinksReadForTests);
                Data.StoreRoom.TransactionEndedForTests = () =>
                {
                    Data.StoreRoom.TransactionEndedForTests = null;
                    asItEnded = other.Admitted(Ask).Said;
                };
                if (commit) db.Commit();
                else db.Rollback();
            }
            finally
            {
                Data.StoreRoom.TransactionEndedForTests = null;
                db.Rollback();
            }
            var expected = commit ? "c" : "b";
            Assert.Equal(expected, asItEnded);
            Assert.Equal(expected, other.Admitted(Ask).Said);
            Assert.Equal(expected, Ask());
        }

        [Fact]
        public async Task SignedWalkExtendsAtTheEndAndReadsAgainWhenAnyEarlierStepChanges()
        {
            using var heights = new BookingHeights();
            await Start();
            const string uid = "walk";
            var payment = new VaultPaymentRow { SmartContractUID = uid, Txid = "a", Inputs = new() { "first" }, SeenAtVfxHeight = Tip };
            BtcAttestStore.SavePayment(payment);
            var a = PaidInstead(uid, "z-ref", "a", "b", "second");
            var b = PaidInstead(uid, "b-ref", "b", "c", "third");
            BtcAttestStore.SaveWithdrawal(a);
            VaultPaymentRow Ask() => BtcWithdrawals.AsSigned(BtcAttestStore.Payment("a", uid)!, Tip + 1);
            Assert.Equal("b", Ask().Txid);
            var at = BtcWithdrawals.SignedLinksReadForTests;
            BtcAttestStore.SaveWithdrawal(b);
            var last = Ask();
            Assert.Equal("c", last.Txid);
            Assert.Equal("third", last.Inputs.Single());
            Assert.Equal(at + 2, BtcWithdrawals.SignedLinksReadForTests); // b to c, then the end
            last.Inputs.Clear();
            Assert.Equal("third", Ask().Inputs.Single());

            var c = PaidInstead(uid, "c-ref", "other", "d", "fourth");
            c.IsBridgeExit = true;
            BtcAttestStore.SaveWithdrawal(c);
            at = BtcWithdrawals.SignedLinksReadForTests;
            BtcWithdrawals.NoteSignedFor(payment, "c", c);
            Assert.Equal("d", Ask().Txid);
            Assert.Equal(at + 2, BtcWithdrawals.SignedLinksReadForTests);
            Globals.SignedExitPaymentSettlesHeight = Tip + 2;
            Assert.Equal("c", Ask().Txid);
            Globals.SignedExitPaymentSettlesHeight = 1;
            Assert.Equal("d", Ask().Txid);
            var db = BtcAttestStore.Db;
            Assert.True(db.BeginTrans());
            try
            {
                b.State = VaultWithdrawalState.Pinned;
                BtcAttestStore.SaveWithdrawal(b);
                Assert.Equal("b", Ask().Txid);
            }
            finally { db.Rollback(); }
            Assert.Equal("d", Ask().Txid);

            // An earlier reference takes precedence, including after a rewind opens that row again.
            var earlier = PaidInstead(uid, "a-ref", "a", "e", "fifth");
            BtcAttestStore.SaveWithdrawal(earlier);
            Assert.Equal("e", Ask().Txid);
            earlier.State = VaultWithdrawalState.Waiting;
            BtcAttestStore.SaveWithdrawal(earlier);
            Assert.Equal("d", Ask().Txid);
            payment.SignedFor = null;
            BtcAttestStore.SavePayment(payment);
            Assert.Equal("c", Ask().Txid);
            // Returning to a transaction already followed ends on the pin that led back to it.
            BtcAttestStore.SaveWithdrawal(PaidInstead(uid, "again", "c", "b", "back"));
            Assert.Equal("back", Ask().Inputs.Single());
        }

        [Fact]
        public async Task SignedWalkAgreesWithTheWholeRowsAsThePaymentsAndPinsChange()
        {
            using var heights = new BookingHeights();
            await Start();
            var random = new Random(918);
            const string uid = "TestVault";
            var rows = Enumerable.Range(0, 24).Select(i => PaidInstead(uid, $"r{i}", $"{i % 12}", $"{i % 12 + 1}", $"coin{i}")).ToArray();
            BtcAttestStore.SaveWithdrawals(rows, null);
            for (int step = 0; step < 120; step++)
            {
                var row = rows[random.Next(rows.Length)];
                row.State = random.Next(4) == 0 ? VaultWithdrawalState.Waiting : VaultWithdrawalState.Settled;
                row.IsBridgeExit = random.Next(3) == 0;
                row.IsSweep = random.Next(8) == 0;
                row.SettledTxid = row.Pins[1].Txid = random.Next(14).ToString();
                row.Pins[1].FeeSats = step;
                BtcAttestStore.SaveWithdrawal(row);
                for (int start = 0; start < 14; start++)
                {
                    var payment = new VaultPaymentRow { SmartContractUID = uid.ToLowerInvariant(), Txid = start.ToString(), SignedFor = new() };
                    if (step % 3 != 0) payment.SignedFor.Add(new PaymentSignedFor { Txid = random.Next(14).ToString(), Ref = rows[random.Next(rows.Length)].Ref });
                    Globals.SignedExitPaymentSettlesHeight = step % 2 == 0 ? 1 : long.MaxValue;
                    var seen = new HashSet<string>(StringComparer.Ordinal);
                    var id = payment.Txid;
                    VaultPin? last = null;
                    while (seen.Add(id))
                    {
                        var pin = BtcAttestStore.WithdrawalsPinnedBy(payment.SmartContractUID, id)
                            .Where(r => r.Pins.Any(p => p.Txid == id && p.ByUnfixedPayment != true))
                            .OrderBy(r => r.Ref, StringComparer.Ordinal)
                            .Concat(payment.SignedFor.Where(t => t.Txid == id).Select(t => BtcAttestStore.Withdrawal(t.Ref)!))
                            .Where(r => !r.IsSweep && r.State == VaultWithdrawalState.Settled && r.SettledTxid != id && (!r.IsBridgeExit || step % 2 == 0))
                            .SelectMany(r => r.Pins.Where(p => p.Txid == r.SettledTxid && p.ByUnfixedPayment == true)).FirstOrDefault();
                        if (pin == null) break;
                        id = (last = pin).Txid;
                    }
                    var found = BtcWithdrawals.AsSigned(payment, Tip + 1);
                    Assert.Equal(id, found.Txid);
                    Assert.Equal(last?.Inputs ?? payment.Inputs, found.Inputs);
                    Assert.Equal(last?.FeeSats ?? 0, found.InputSats - found.Outputs.Sum(o => o.Sats));
                }
            }
        }

        [Fact]
        public async Task ABlockOnAnotherVaultDoesNotSendReceivedBookingsBackThroughTheWalk()
        {
            using var heights = new BookingHeights();
            await Start();
            var vault = await CreateVault(Tip + 1, keyHolders: Signers);
            var uid = vault.Uid;
            await OwnerBalanceHeld(uid, vault.Script);
            var other = await CreateVault(Tip + 1, keyHolders: Signers);
            await OwnerBalanceHeld(other.Uid, other.Script);
            await MineAndReport(Pay(vault.Script, 20_000));
            var coin = BtcAttestStore.FreeCoinsOf(uid).Single();
            var request = Request(uid, 15_000, 10);
            var payment = Spending(coin, (Destination, 14_000L), (vault.Script, 5_000L));
            await MineAndReport(payment);
            var first = payment.GetHash().ToString();
            string Id(int i) => i == 0 ? first : i.ToString("x64");
            BtcAttestStore.SaveWithdrawals(Enumerable.Range(0, 100).Select(i =>
                PaidInstead(uid, $"row{i}", Id(i), Id(i + 1), coin.Outpoint)).ToArray(), null);
            var tx = BtcPaymentBooking.Create(request, uid, first, Array.Empty<BtcPaymentBooking.Attestation>());
            Assert.True(BtcPaymentBooking.TryParse(tx.Data, out var booking, out var error), error);
            var height = Next(retry: false);
            using var arriving = new ArrivingBookings();
            string? Ask() => arriving.Admitted(() => BtcPaymentBooking.Refusal(booking!, height, out _, admission: true)).Said;
            var refusal = Ask();
            Assert.Contains(Id(100), refusal);
            var before = BtcWithdrawals.SignedLinksReadForTests;
            var db = BtcAttestStore.Db;
            Assert.True(db.BeginTrans());
            try
            {
                BtcAttestStore.SaveWithdrawal(PaidInstead(other.Uid, "other", "x", "y", "coin"));
                for (int i = 0; i < 3; i++) Assert.Equal(refusal, Ask());
                Assert.Equal(before, BtcWithdrawals.SignedLinksReadForTests);
            }
            finally { db.Rollback(); }
            var replies = new List<string?>();
            VaultFigureReads.NotedForTests = touched =>
            {
                if (touched == other.Uid) replies.Add(Ask());
            };
            var (taken, why) = await InPeerBlock(NewKey(), Enumerable.Range(0, 10).Select(_ => Request(other.Uid, 15_000, 10)).ToArray());
            VaultFigureReads.NotedForTests = null;
            Assert.True(taken, why);
            Assert.True(replies.Count >= 10, $"only {replies.Count} bookings were judged");
            Assert.All(replies, said => Assert.Equal(refusal, said));
            Assert.Equal(refusal, Ask());
            Assert.Equal(before, BtcWithdrawals.SignedLinksReadForTests);
            var kept = BtcAttestStore.Payment(first, uid)!;
            kept.Dropped = true;
            BtcAttestStore.SavePayment(kept);
            Assert.Contains("no longer", BtcPaymentBooking.Refusal(booking!, height, out _, admission: true));
            kept.Dropped = false;
            kept.ClaimedByRef = "claimed";
            BtcAttestStore.SavePayment(kept);
            Assert.Contains("already settled", BtcPaymentBooking.Refusal(booking!, height, out _, admission: true));
        }
    }
}
