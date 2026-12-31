using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Data;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    public partial class VaultReadsOncePerPassTests
    {
        /// <summary>
        /// Two bookings in one block, of payments that spent many coins of their vault. The withdrawal each settles is written on every coin of its payment, and nothing else of a
        /// coin changes, whether the coins are written one by one or in groups of any size. The second booking reads no more of the vault's withdrawals after groups than after coins
        /// written one by one.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task TheCoinsOfABookedPayment_AreWrittenInGroups_EachAsWrittenByItself(bool ofPaid)
        {
            using var heights = new BookingHeights();
            await Start();
            async Task<(long RowsRead, int Groups)> With(int? together)
            {
                var (uid, books, payments) = await PaymentsOfManyCoins(450, ofPaid);
                var before = BtcAttestStore.CoinsOf(uid).ToDictionary(c => c.Outpoint);
                var total = BtcAttestStore.Total(uid);

                using var counts = CountedAttestStore.Install();
                using var grouped = new PutBackAfter(() => (BtcAttestStore.WrittenTogetherForTests, BtcAttestStore.BeforeCommitForTests) = (null, null));
                var groups = 0;
                (BtcAttestStore.WrittenTogetherForTests, BtcAttestStore.BeforeCommitForTests) = (together, () => groups++);
                await JudgedThenApplied(Next(retry: false), books);
                var read = counts.Documents(BtcAttestStore.Withdrawals);

                var settled = BtcAttestStore.WithdrawalsOf(uid, VaultWithdrawalState.Settled);
                foreach (var payment in payments)
                    foreach (var outpoint in payment.Inputs)
                    {
                        var expected = before[outpoint];
                        (expected.PinnedToRef, expected.LastModifiedHeight) = (settled.Single(r => r.SettledTxid == payment.Txid).Ref, Tip);
                        Assert.Equal(JsonConvert.SerializeObject(expected), JsonConvert.SerializeObject(BtcAttestStore.Coin(outpoint)));
                    }
                Assert.Equal((total.UnspentSats, total.PinnedSats), (BtcAttestStore.Total(uid).UnspentSats, BtcAttestStore.Total(uid).PinnedSats));
                return (read, groups);
            }
            var alone = await With(0);
            Assert.Equal((alone.RowsRead, 2 * 3), await With(null));
            Assert.Equal((alone.RowsRead, 2 * 65), await With(7));
            Assert.Equal(0, alone.Groups);
        }

        /// <summary>
        /// The store fails at a coin in the middle of a group: the booking throws, so its block is not applied, and what is left is what coins written one by one leave. Those
        /// before it have their withdrawal, those from it on do not, and nothing is settled.
        /// </summary>
        [Fact]
        public async Task AFailureAmongTheCoinsOfABookedPayment_LeavesWhatCoinsWrittenOneByOneLeave()
        {
            using var heights = new BookingHeights();
            await Start();
            async Task<(int Coins, bool Claimed)> LeftWith(int? together)
            {
                var (uid, books, payments) = await PaymentsOfManyCoins(450, ofPaid: true);
                using var counts = CountedAttestStore.Install();
                using var grouped = new PutBackAfter(() => (BtcAttestStore.WrittenTogetherForTests, BtcAttestStore.BeforeCommitForTests) = (null, null));
                BtcAttestStore.WrittenTogetherForTests = together;
                var payment = payments.Single(p => books[0].Data.Contains(p.Txid));
                var reads = 0;
                using (StateWriteContext.WritingAt(Tip + 1))
                using (VaultFigureReads.Open())
                {
                    counts.CoinRead = () => { if (++reads == 310) throw new System.IO.IOException("planted"); };
                    var failed = Record.Exception(() => BtcPaymentBooking.Apply(books[0], Tip + 1));
                    counts.CoinRead = null;
                    Assert.Contains("planted", failed?.ToString() ?? "");
                }
                var written = payment.Inputs.Select(o => BtcAttestStore.Coin(o)!.PinnedToRef != null).ToList();
                var left = written.Count(w => w);
                Assert.Equal(Enumerable.Range(0, written.Count).Select(n => n < left), written);
                Assert.DoesNotContain(BtcAttestStore.WithdrawalsOf(uid, VaultWithdrawalState.Settled), r => r.SettledTxid == payment.Txid);
                return (left, BtcAttestStore.Payment(payment.Txid, uid)!.ClaimedByRef != null);
            }
            var alone = await LeftWith(0);
            Assert.InRange(alone.Coins, 201, 310); // in the second group of the usual size
            Assert.Equal(alone, await LeftWith(null));
            Assert.Equal(alone, await LeftWith(7));
        }

        /// <summary>Two payments to book that each spent <paramref name="coins"/> more coins of their vault, with forty held withdrawals they could pay.</summary>
        private async Task<(string Uid, VfxTx[] Books, List<VaultPaymentRow> Payments)> PaymentsOfManyCoins(int coins, bool ofPaid)
        {
            var (uid, _, books) = await PaymentsToBook(2, ofPaid);
            var payments = BtcAttestStore.PaymentsOf(uid).Where(p => p.ClaimedByRef == null).ToList();
            Assert.Equal(2, payments.Count);
            BtcAttest19_EscapeTests.SeedCoins(uid, KeyScriptOf(uid), 2 * coins, i => 1_000 + i, (c, i) =>
            {
                var by = payments[i / coins];
                (c.Status, c.FreeOf, c.SpentByTxid, c.SpentInHeight, c.CreatedInHeight) = (VaultCoinStatus.Spent, null, by.Txid, by.BitcoinHeight, 1);
                by.Inputs.Add(c.Outpoint);
                by.InputSats += c.ValueSats;
                by.Outputs.Single(o => o.Sats != 14_000).Sats += c.ValueSats;
            }, "spent");
            using (StateWriteContext.WritingAt(Tip))
            {
                foreach (var payment in payments) BtcAttestStore.SavePayment(payment);
                for (var n = 0; n < 40; n++)
                {
                    var row = HeldRequest(uid, n, DestinationHex, 15_000, 1.ToString("x64"));
                    row.RequestHash = (900_000L + n + 1_000L * Tip).ToString("x64");
                    BtcAttestStore.SaveWithdrawal(row);
                    Assert.True(VBTCWithdrawalRequest.Save(new VBTCWithdrawalRequest
                    {
                        RequestorAddress = row.Requester, OriginalRequestTime = 1, OriginalSignature = row.RequestHash, OriginalUniqueId = row.RequestHash, Timestamp = 1,
                        SmartContractUID = uid, Amount = row.AmountSats / 100_000_000M, BTCDestination = BtcDest, FeeRate = 10, TransactionHash = row.RequestHash,
                        Status = VBTCWithdrawalStatus.Requested,
                    }, true));
                }
            }
            return (uid, books, payments);
        }

        private static string KeyScriptOf(string uid) => BtcAttestStore.FreeCoinsOf(uid).First().ScriptHex!;

        private sealed record PutBackAfter(System.Action Put) : System.IDisposable
        {
            public void Dispose() => Put();
        }
    }
}
