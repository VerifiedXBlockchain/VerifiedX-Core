using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>From PaymentBookingsPerBlockHeight a block carries at most BlockWithdrawalCap.MaxBookingsPerBlock payment bookings: real ones, in a peer's block and through the pool.</summary>
    public partial class VaultReadsOncePerPassTests
    {
        private const int MostBookings = BlockWithdrawalCap.MaxBookingsPerBlock;

        private static int BookingsIn(IEnumerable<VfxTx> block) => block.Count(t => t.TransactionType == TransactionType.VBTC_V2_PAYMENT_BOOKED);

        /// <summary>A peer's block with one booking more than a block carries is refused from the height and books nothing; one with as many is taken, and so is the larger one below the height.</summary>
        [Theory]
        [InlineData(0, MostBookings, true)]
        [InlineData(0, MostBookings + 1, false)]
        [InlineData(-1, MostBookings + 1, false)]
        [InlineData(1, MostBookings + 1, true)]
        public async Task APeersBlock_BooksNoMorePayments_ThanABlockCarries(int heightAfterTheBlocks, int count, bool taken)
        {
            using var heights = new BookingHeights();
            var prior = Globals.PaymentBookingsPerBlockHeight;
            try
            {
                await Start();
                var (uid, requests, books) = await PaymentsToBook(count, ofPaid: false);
                Globals.PaymentBookingsPerBlockHeight = Tip + 1 + heightAfterTheBlocks;
                var (was, why) = await InPeerBlock(NewKey(), books);
                Assert.True(taken == was, why);
                Assert.Equal(taken ? count : 0, requests.Count(r => BtcAttestStore.Withdrawal(BtcWithdrawals.RefOf(r.Hash, uid))?.State == VaultWithdrawalState.Settled));
            }
            finally { Globals.PaymentBookingsPerBlockHeight = prior; }
        }

        /// <summary>
        /// More bookings than a block carries wait: a producer checks and takes as many as a block carries, a peer takes its block, and the others go into the
        /// next ones until every payment is booked. A second vault's one booking is in the first block, whatever the other has waiting.
        /// </summary>
        [Fact]
        public async Task BookingsThatWait_GoIntoTheNextBlocks_AndAnotherVaultsIsNotBehindThem()
        {
            using var heights = new BookingHeights();
            var prior = Globals.PaymentBookingsPerBlockHeight;
            var (check, clock) = (TransactionData.FullCheckingForTests, TransactionData.ProposalMilliseconds);
            try
            {
                await Start();
                TransactionData.ProposalMilliseconds = () => 1; // however busy the machine is, no lane's time runs out
                var (many, requests, books) = await PaymentsToBook(2 * MostBookings + 1, ofPaid: false);
                var (other, one, itsBook) = await PaymentsToBook(1, ofPaid: false);
                Globals.PaymentBookingsPerBlockHeight = Tip + 1;
                var waiting = books.Concat(itsBook).ToList();
                bool Booked(VfxTx request, string uid) => BtcAttestStore.Withdrawal(BtcWithdrawals.RefOf(request.Hash, uid))?.State == VaultWithdrawalState.Settled;
                for (var left = waiting.Count; left > 0; left = waiting.Count)
                {
                    while ((Tip + 1) % BtcAttestRules.TakeRetryBlocks == 0) await Apply(Tip + 1);
                    var full = new HashSet<string>();
                    TransactionData.FullCheckingForTests = tx => { if (tx.TransactionType == TransactionType.VBTC_V2_PAYMENT_BOOKED) full.Add(tx.Hash); };
                    var chosen = await ThroughThePool(waiting);
                    Assert.Equal(Math.Min(MostBookings, left), BookingsIn(chosen));
                    Assert.Equal(BookingsIn(chosen), full.Count); // the others are not even checked for this block
                    var (taken, why) = await InPeerBlock(NewKey(), chosen.ToArray());
                    Assert.True(taken, why);
                    Assert.True(Booked(one[0], other));
                    waiting.RemoveAll(b => chosen.Any(c => c.Hash == b.Hash));
                }
                Assert.All(requests, r => Assert.True(Booked(r, many)));
            }
            finally
            {
                (TransactionData.FullCheckingForTests, TransactionData.ProposalMilliseconds) = (check, clock);
                Globals.PaymentBookingsPerBlockHeight = prior;
            }
        }
    }
}
