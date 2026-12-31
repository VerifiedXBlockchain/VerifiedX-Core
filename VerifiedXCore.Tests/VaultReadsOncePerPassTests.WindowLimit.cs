using System;
using System.Collections.Generic;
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
        public async Task PaymentsReadForOneBlock_FollowAClaimAndAnAddition_OrGiveTheSameAnswerReadAgain()
        {
            await Start();
            var prior = (KeptPaymentsCache.MaxBytesForTests, KeptPaymentsCache.BlockMaxBytesForTests, Globals.SignedPaymentSettlesHeight);
            try
            {
                KeptPaymentsCache.MaxBytesForTests = 0;
                Globals.SignedPaymentSettlesHeight = 1;
                using var write = StateWriteContext.WritingAt(Tip);
                var address = BookingAddress(3);
                List<(string Payment, long Sats, long Units, long Work)> Run(string vault, bool fits)
                {
                    KeptPaymentsCache.ForgetAll();
                    KeptPaymentsCache.BlockMaxBytesForTests = fits ? 16_384 : 512;
                    BtcAttestStore.SaveWithdrawal(HeldForBooking(vault, "held-" + vault, address, 15_000));
                    var first = BookingPayment(vault, 1, 91, Tip, (address, 14_000));
                    BtcAttestStore.SavePayment(first);
                    var answers = new List<(string, long, long, long)>();
                    var before = KeptPaymentsCache.StoreReadsForTests;
                    void Ask(string? expected)
                    {
                        var read = new BtcWithdrawals.AwaitedRead(Tip, null);
                        Assert.True(read.Read(vault, null, long.MaxValue, long.MaxValue, long.MaxValue));
                        if (expected == null) Assert.Empty(read.Payments);
                        else Assert.Equal(expected, Assert.Single(read.Payments).Key);
                        var match = read.Payments.SingleOrDefault();
                        answers.Add((match.Key ?? "", match.Value, read.Units, read.Work));
                    }
                    Ask(first.Txid);
                    Ask(first.Txid);
                    first.ClaimedByRef = "paid";
                    BtcAttestStore.SavePayment(first);
                    Ask(null);
                    var second = BookingPayment(vault, 2, 92, Tip, (address, 14_000));
                    BtcAttestStore.SavePayment(second);
                    Ask(second.Txid);
                    Ask(second.Txid);
                    Assert.Equal(fits ? 1 : answers.Count, KeptPaymentsCache.StoreReadsForTests - before);
                    KeptPaymentsCache.NextBlockForTests();
                    Ask(second.Txid);
                    Assert.Equal(fits ? 2 : answers.Count, KeptPaymentsCache.StoreReadsForTests - before);
                    return answers;
                }
                Assert.Equal(Run("payment-a", false), Run("payment-b", true));
            }
            finally
            {
                (KeptPaymentsCache.MaxBytesForTests, KeptPaymentsCache.BlockMaxBytesForTests, Globals.SignedPaymentSettlesHeight) = prior;
                KeptPaymentsCache.ForgetAll();
            }
        }
    }
}
