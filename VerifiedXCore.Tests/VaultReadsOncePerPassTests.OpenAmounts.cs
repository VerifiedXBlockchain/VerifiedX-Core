using System;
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
        public async Task ABookingForAnAddressWithManyOtherAmounts_ExaminesOnlyTheRowsItMayPay()
        {
            using var heights = new BookingHeights();
            await Start();
            const int others = 20_000;
            const string uid = "00000000000000000000000000000001:1755000001";
            var address = BookingAddress(61);
            VaultWithdrawalRow Open(int i) => new()
            {
                SmartContractUID = uid, Ref = $"{i:x8}|{uid}", RequestHash = i.ToString("x64"),
                State = VaultWithdrawalState.Waiting, RequestVfxHeight = 2, DestinationScriptHex = address,
                AmountSats = i == others ? 50_000 : i % 2 == 0 ? 10_000 + i : 80_000 + i
            };
            var rows = BtcAttestStore.Db.GetCollection<VaultWithdrawalRow>(BtcAttestStore.Withdrawals);
            rows.Insert(Enumerable.Range(0, others + 1).Select(Open));
            var settled = new VaultWithdrawalRow { SmartContractUID = uid, Ref = "done|" + uid, State = VaultWithdrawalState.Settled };
            var wanted = Open(others).Ref;
            using var checking = VaultFigureReads.Open();
            var start = BtcWithdrawals.PayoutRows.OwedRowsForTests;
            var steps = BtcWithdrawals.PayoutRows.OwedStepsForTests;
            for (var i = 0; i < 100; i++)
            {
                var payment = BookingPayment(uid, i + 1, 100, Tip, (address, 49_000));
                Assert.Equal(wanted, BtcWithdrawals.OwedInstead(settled, payment, Tip + 1, null)?.Ref);
            }
            Console.WriteLine($"Looked at {BtcWithdrawals.PayoutRows.OwedRowsForTests - start} rows and tested {BtcWithdrawals.PayoutRows.OwedStepsForTests - steps} bounds.");
            Assert.InRange(BtcWithdrawals.PayoutRows.OwedRowsForTests - start, 100, 300);
            Assert.InRange(BtcWithdrawals.PayoutRows.OwedStepsForTests - steps, 1, 100_000);
        }

        [Theory]
        [InlineData(37, false)]
        [InlineData(59, true)]
        public async Task OpenAmounts_AgreeWithTheAgeWalkAsRowsChange(int seed, bool heldAndShortfall)
        {
            using var heights = new BookingHeights();
            await Start();
            var vault = await CreateVault(Tip + 1, keyHolders: Signers);
            await MineAndReport(Pay(vault.Script, 200_000_000));
            await ValidThenApply(Tip + 1, TransferTo(vault.Uid, 1.5M, Signers[0]));
            var coin = BtcAttestStore.FreeCoinsOf(vault.Uid).Single(c => c.ValueSats == 200_000_000);
            await MineAndReport(Spending(coin, (Elsewhere(), 100_000_000L), (vault.Script, 99_999_000L)));
            var uid = vault.Uid;
            var height = Tip + 1;
            var earlier = (Globals.WithdrawalWorkInTurnsHeight, Globals.WithdrawalOwnScriptAttributionHeight);
            var draw = new Random(seed);
            T One<T>(params T[] options) => options[draw.Next(options.Length)];
            var addresses = new[] { BookingAddress(12), BookingAddress(13), new string('a', 86), new string('b', 90),
                BtcAttestStore.ScriptRowsForVault(uid).First().ScriptHex };
            var settled = new VaultWithdrawalRow { SmartContractUID = uid, Ref = "done|" + uid, State = VaultWithdrawalState.Settled };
            var own = BookingPayment(uid, 123, 100, height, (addresses[0], 19_000), (addresses[1], 14_000));
            using var write = StateWriteContext.WritingAt(height);
            try
            {
                Globals.SignedPaymentSettlesHeight = Globals.VaultShortfallSharedFromStartHeight =
                    Globals.TakeoverPayoutBoundHeight = Globals.WithdrawalWorkInTurnsHeight =
                    Globals.WithdrawalOwnScriptAttributionHeight = heldAndShortfall ? height : height + 1;
                if (heldAndShortfall) Assert.True(BtcWithdrawals.ShortfallOf(uid, height).Owner < 0);

                void Save(int n, VaultWithdrawalState state)
                {
                    var row = HeldRequest(uid, n, One(addresses), One(15_000L, 20_000L, 20_000L, 45_000L), own.Txid);
                    row.State = state;
                    row.RequestVfxHeight = draw.Next(1, 6);
                    row.MinPayoutShareSats = One(0L, 0L, 14_000L, 19_000L, 40_000L);
                    row.ShortfallShareSats = One(0L, 0L, 600L, 4_000L);
                    if (n % 9 == 0) row.ShareGivenBackOnLocks = new() { new VerifiedXCore.Bitcoin.Models.PoolUnlockAllocation { LockId = "part", SmartContractUID = uid, UnlockAmount = 0.000003M } };
                    BtcAttestStore.SaveWithdrawal(row);
                }

                using var operation = VaultFigureReads.Open();
                for (var n = 0; n < 160; n++) Save(n, One(VaultWithdrawalState.Waiting, VaultWithdrawalState.Pinned, VaultWithdrawalState.Held));
                var steps = BtcWithdrawals.PayoutRows.OwedStepsForTests;
                int paid = 0, missed = 0;
                for (var i = 0; i < 80; i++)
                {
                    Save(draw.Next(160), One(VaultWithdrawalState.Waiting, VaultWithdrawalState.Held, VaultWithdrawalState.Pinned, VaultWithdrawalState.Settled));
                    if (i % 8 == 0)
                    {
                        own.ClaimedByRef = i % 16 == 0 ? null : "taken";
                        BtcAttestStore.SavePayment(own);
                    }
                    var outputs = Enumerable.Range(0, draw.Next(1, 6))
                        .Select(_ => (One(addresses).ToUpperInvariant(), One(400L, 10_000L, 14_000L, 19_000L, 18_700L, 44_000L, 50_000L))).ToArray();
                    var payment = BookingPayment(uid, 500 + i, 100, height, outputs);
                    var actual = Text(BtcWithdrawals.OwedInstead(settled, payment, height, null));
                    BtcWithdrawals.PaymentIndexOffForTests = true;
                    VaultFigureReads.OffForTests = true;
                    try { Assert.Equal(Text(BtcWithdrawals.OwedInstead(settled, payment, height, null)), actual); }
                    finally { BtcWithdrawals.PaymentIndexOffForTests = VaultFigureReads.OffForTests = false; }
                    if (actual == "none") missed++; else paid++;
                }
                Assert.True(paid > 0 && missed > 0);
                Assert.True(BtcWithdrawals.PayoutRows.OwedStepsForTests > steps);
            }
            finally { (Globals.WithdrawalWorkInTurnsHeight, Globals.WithdrawalOwnScriptAttributionHeight) = earlier; }
        }
    }
}
