using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class VaultReadsOncePerPassTests
    {
        [Fact]
        public async Task QueuingAndSavingAGroupOfPayments_KeepsCoinWaitsAndCountsEachWrite()
        {
            await Start();
            using var writing = StateWriteContext.WritingAt(Tip);
            var group = new BtcAttestStore.NewPayments(null);
            long coins = BtcAttestStore.CoinsVersion;
            long thread = BtcAttestStore.WritesOnThisThread;
            for (var n = 1; n <= 2; n++)
                group.Add(BookingPayment("vault", n, 100, Tip, (DestinationHex, 14_000)));
            Assert.Equal(thread + 2, BtcAttestStore.WritesOnThisThread);
            long queued = BtcAttestStore.CoinsVersion;
            group.Write();
            Assert.Equal(4L, group.NotedAgain);
            Assert.Equal(thread + 2, BtcAttestStore.WritesOnThisThread - group.NotedAgain);
            Assert.Equal(coins, queued);
            Assert.Equal(coins, BtcAttestStore.CoinsVersion);
        }

        [Fact]
        public async Task TransferFiguresReadDuringAGroup_SeeTheCommittedCoinsAtTheSameTip()
        {
            await Start();
            var vault = await CreateVault(Tip + 1, keyHolders: Signers);
            await MineAndReport(Pay(vault.Script, 50_000));
            using var other = new NodeThread();
            long Read() => other.Run(() =>
            {
                using var reading = VaultFigureReads.Open(admission: true, transfer: true);
                return Task.FromResult(BtcVaultKeys.BackingSats(vault.Uid));
            });
            var before = BtcVaultKeys.BackingSats(vault.Uid);
            var coin = BtcAttestStore.FreeCoinsOf(vault.Uid).Single();
            using var writing = StateWriteContext.WritingAt(Tip);
            using var group = new BtcAttestStore.CoinsTogether(null);
            group.Next();
            coin.Status = VaultCoinStatus.Spent;
            BtcAttestStore.SaveCoin(coin, BtcAttestStore.Coin(coin.Outpoint));
            Assert.Equal(before, Read());
            group.Done();
            var after = BtcVaultKeys.BackingSats(vault.Uid);
            Assert.Equal(before - 50_000L, after);
            Assert.Equal(after, Read());
        }

        /// <summary>A coin written after a booking of the same block is seen: what the booking wrote is not taken off the version the coins move.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ACoinWrittenAfterABooking_IsSeenInTheYoungSatsOfItsBlock(bool askedBetween)
        {
            await Start();
            while (Tip < H1 + 16) await Apply(Tip + 1);
            var vault = await CreateVault(Tip + 1, keyHolders: Signers);
            await MineAndReport(Pay(vault.Script, 50_000));
            using var writing = StateWriteContext.WritingAt(Tip);
            using var block = VaultFigureReads.Open();
            Assert.Equal(0, BtcDepositMaturity.YoungSats(vault.Uid));
            using (var booking = new VaultFigureReads.Booking("booked"))
            {
                BtcAttestStore.AddShareReturn(vault.Uid, 0);
                booking.Settled = true;
            }
            var reads = VaultFigureReads.ReadsInScope;
            if (askedBetween) Assert.Equal(0, BtcDepositMaturity.YoungSats(vault.Uid));
            Assert.Equal(reads, VaultFigureReads.ReadsInScope);
            var coin = BtcAttestStore.FreeCoinsOf(vault.Uid).Single();
            (coin.CreditedAtVfxHeight, coin.RequiredDepthAtCredit) = (1, BtcDepositMaturity.MostRequired);
            BtcAttestStore.SaveCoin(coin, BtcAttestStore.Coin(coin.Outpoint));
            Assert.Equal(50_000, BtcDepositMaturity.YoungSats(vault.Uid));
        }
    }
}
