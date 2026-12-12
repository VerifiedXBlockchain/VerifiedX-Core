using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From SweepRateRingHeight a new sweep's fee rate is read from the last 64 paid withdrawals kept in state, as their median
    /// weighted by amount, between 10 and 100 sat/vB. Below it every withdrawal row of the last thousand blocks was read every
    /// thirtieth block (request spam slowed every node), and the lower quartile of one sample per requester let withdrawals
    /// from fresh addresses set every re-keyed vault's sweep to 1,000 sat/vB.
    /// </summary>
    public partial class BtcAttest21_VaultRekeyTests
    {
        private static void SetRing(params (long Rate, long Weight)[] samples) =>
            DbContext.DB_BtcAttest.GetCollection<VaultFigures.SweepRateRow>(VaultFigures.SweepRates).Upsert(new VaultFigures.SweepRateRow
            {
                Samples = samples.Select(s => new VaultFigures.SweepRateSample { Rate = s.Rate, Weight = s.Weight }).ToList(),
            });

        /// <summary>Paid withdrawals of the last thousand blocks, one requester each, written as the store holds them.</summary>
        private static void PaidRows(int count, long rate, long amountSats, long requestedAt)
        {
            for (var i = 0; i < count; i++)
                BtcAttestStore.SaveWithdrawal(new VaultWithdrawalRow
                {
                    Ref = $"paid-{rate}-{i}-{Guid.NewGuid():N}", SmartContractUID = "v", Requester = $"xFresh{i}-{rate}", AmountSats = amountSats, FeeRate = rate,
                    RequestVfxHeight = requestedAt, State = VaultWithdrawalState.Settled, SettledTxid = "t",
                });
        }

        [Fact]
        public async Task FromTheHeight_APaidWithdrawal_JoinsTheSweepRatesSamples()
        {
            var prior = Globals.SweepRateRingHeight;
            Globals.SweepRateRingHeight = 1;
            try
            {
                await Start();
                var vault = await CreateVault(H1 + 1, keyHolders: Signers);
                await Deposit(vault.Script, 200_000);
                Assert.NotNull(VaultFigures.SweepRateRing());                               // built at a block start
                var request = await Mine(Request(vault.Uid, 0.0005M, feeRate: 20));
                await SignAndConfirm(Row(request, vault.Uid).Pins[0]);
                var sample = Assert.Single(VaultFigures.SweepRateRing()!.Samples);
                Assert.Equal(20, sample.Rate);
                Assert.Equal(50_000, sample.Weight);
                Assert.Equal(BtcWithdrawals.SweepFeeRate, BtcWithdrawals.SweepRateAt(Tip + 1)); // fewer than five samples
            }
            finally { Globals.SweepRateRingHeight = prior; }
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task WithdrawalsFromFreshAddresses_DoNotSetTheSweepRate_FromTheHeight(bool fromTheHeight)
        {
            var prior = Globals.SweepRateRingHeight;
            Globals.SweepRateRingHeight = fromTheHeight ? 1 : long.MaxValue;
            try
            {
                await Start();
                // Two honest requesters at 10 sat/vB, and seven small withdrawals at 1,000 from fresh addresses.
                PaidRows(2, 10, 1_000_000, Tip);
                PaidRows(7, 1_000, 154_546, Tip);
                SetRing(Enumerable.Repeat((10L, 1_000_000L), 2).Concat(Enumerable.Repeat((1_000L, 154_546L), 7)).ToArray());
                Assert.Equal(fromTheHeight ? 10 : 1_000, BtcWithdrawals.SweepRateAt(Tip + 1));
            }
            finally { Globals.SweepRateRingHeight = prior; }
        }

        [Fact]
        public async Task FromTheHeight_TheSweepRate_IsReadFromTheRingAlone_AndIsAtMost100()
        {
            var prior = Globals.SweepRateRingHeight;
            Globals.SweepRateRingHeight = 1;
            try
            {
                await Start();
                SetRing(Enumerable.Repeat((30L, 100_000L), 5).ToArray());
                PaidRows(2_000, 900, 10_000, Tip);                                         // a window full of requests: not read
                Assert.Equal(30, BtcWithdrawals.SweepRateAt(Tip + 1));
                SetRing(Enumerable.Repeat((900L, 100_000L), 5).ToArray());
                Assert.Equal(BtcWithdrawals.SweepSampledMaxFeeRate, BtcWithdrawals.SweepRateAt(Tip + 1));
            }
            finally { Globals.SweepRateRingHeight = prior; }
        }
    }
}
