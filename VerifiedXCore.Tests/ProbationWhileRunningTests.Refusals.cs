using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class ProbationWhileRunningTests
    {
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AStopUntilRestartRefusesBlocksWithoutHoldingPeerTurns(bool failedRestore)
        {
            await Start();
            void Stop()
            {
                if (failedRestore) SnapshotRestoreUtility.SetStateDestroyedForTests();
                else Globals.DatabaseCorruptionDetected = true;
            }
            void Clear()
            {
                SnapshotRestoreUtility.ClearStateDestroyed();
                Globals.DatabaseCorruptionDetected = false;
            }
            try
            {
                Stop();
                Assert.False(BlockValidatorService.BlockUnderWay);
                Assert.False(await TakeABlock());
                Clear();
                BlockValidatorService.BlockLockTakenForTests = Stop;
                Assert.False(await TakeABlock());
                Assert.False(BlockValidatorService.BlockUnderWay);
            }
            finally
            {
                BlockValidatorService.BlockLockTakenForTests = null;
                Clear();
            }
            Assert.True(await TakeABlock());
        }

        internal sealed class RecoveryClock : IDisposable
        {
            private readonly Func<long>? _priorClock = BlockValidatorService.TxFailureClockForTests;
            private readonly Action<Func<Task>>? _priorSchedule = BlockValidatorService.ScheduleTransactionRecoveryForTests;
            public long Now;
            public readonly List<Func<Task>> Scheduled = new();

            public RecoveryClock(bool capture = true)
            {
                BlockValidatorService.TxFailureClockForTests = () => Now;
                if (capture) BlockValidatorService.ScheduleTransactionRecoveryForTests = Scheduled.Add;
            }

            public void Dispose()
            {
                BlockValidatorService.TxFailureClockForTests = _priorClock;
                BlockValidatorService.ScheduleTransactionRecoveryForTests = _priorSchedule;
            }
        }

        private Transaction PaymentForRecovery(V from, long nonce = 0)
        {
            var tx = new Transaction
            {
                Timestamp = TimeUtil.GetTime(), FromAddress = from.Address, ToAddress = Signers[0].Address,
                TransactionType = TransactionType.TX, Amount = 1.0M, Fee = 0.011M, Nonce = nonce
            };
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, from.Key, from.Pub);
            return tx;
        }

        [Theory]
        [InlineData("amount", 10)]
        [InlineData("signature", 10)]
        [InlineData("fee and nonce", 10)]
        [InlineData("fee and nonce", 30)]
        [InlineData("next payment", 30)]
        public async Task TheGenuineBlockEndsTheWaitAfterRefusedCopies(string change, int copies)
        {
            await Start();
            await TakeBlocks(1);
            using var clock = new RecoveryClock();
            var prior = Globals.TXHeightRule4;
            try
            {
                Globals.TXHeightRule4 = 0;
                var original = change == "next payment"
                    ? new[] { PaymentForRecovery(Minter), PaymentForRecovery(Minter, 1) }
                    : new[] { PaymentForRecovery(Minter) };
                var copy = Newtonsoft.Json.JsonConvert.DeserializeObject<Transaction[]>(Newtonsoft.Json.JsonConvert.SerializeObject(original))!;
                switch (change)
                {
                    case "amount": copy[0].Amount = 2.0M; break;
                    case "signature": copy[0].Signature = PaymentForRecovery(Signers[1]).Signature; break;
                    case "fee and nonce":
                        (copy[0].Fee, copy[0].Nonce) = (0.01M, 10);
                        Assert.Equal(copy[0].Hash, copy[0].GetHash());
                        break;
                    case "next payment": copy[1].Nonce++; break;
                }
                for (var i = 1; i <= copies; i++)
                {
                    Assert.False(await TakeABlock(copy));
                    Assert.Empty(clock.Scheduled);
                    Assert.Equal(change == "fee and nonce" ? i : 0, BlockValidatorService.ConsecutiveTxFailures);
                }
                Assert.True(await TakeABlock(original));
                Assert.Equal(0, BlockValidatorService.ConsecutiveTxFailures);
                Assert.Null(BlockValidatorService.FirstTxFailureAt);
                Assert.Empty(clock.Scheduled);
            }
            finally { Globals.TXHeightRule4 = prior; }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task MissingAccountNeedsAFullMinuteWithoutAnAcceptedBlock(bool progress)
        {
            await Start();
            await TakeBlocks(1);
            using var clock = new RecoveryClock();
            var missing = PaymentForRecovery(NewKey());
            var (_, reason) = await TransactionValidatorService.VerifyTX(missing, blockVerify: true, blockHeight: Globals.LastBlock.Height + 1);
            Assert.Equal(TransactionValidatorService.NewAccountNoBalanceReason, reason);
            Assert.False(await TakeABlock(missing));
            if (progress)
            {
                clock.Now += 50_000;
                Assert.True(await TakeABlock());
                Assert.Null(BlockValidatorService.FirstTxFailureAt);
                Assert.False(await TakeABlock(missing));
            }
            var began = clock.Now;
            clock.Now += 59_999;
            for (var i = 1; i < 12; i++) Assert.False(await TakeABlock(missing));
            Assert.Empty(clock.Scheduled);
            Assert.Equal(12, BlockValidatorService.ConsecutiveTxFailures);
            Assert.Equal(began, BlockValidatorService.FirstTxFailureAt);
            clock.Now++;
            Assert.False(await TakeABlock(missing));
            Assert.Single(clock.Scheduled);
            Assert.Null(BlockValidatorService.FirstTxFailureAt);
            Assert.Equal(0, BlockValidatorService.ConsecutiveTxFailures);
        }

        [Fact]
        public async Task AZeroAmountSignedAsZeroIsReadAsTheBlocksCheckReadsIt()
        {
            await Start();
            await TakeBlocks(1);
            using var clock = new RecoveryClock();
            var prior = Globals.CanonicalInputHeight;
            try
            {
                Globals.CanonicalInputHeight = long.MaxValue;
                var from = NewKey();
                var missing = PaymentForRecovery(from);
                missing.Amount = 0M;
                missing.Build();
                missing.Signature = SignatureService.CreateSignature(missing.Hash, from.Key, from.Pub);
                missing.Amount = 0.0M; // as a block carries it
                Assert.NotEqual(missing.Hash, missing.GetHash());
                var (_, reason) = await TransactionValidatorService.VerifyTX(missing, blockVerify: true, blockHeight: Globals.LastBlock.Height + 1);
                Assert.Equal(TransactionValidatorService.NewAccountNoBalanceReason, reason);

                Assert.False(await TakeABlock(missing));
                Assert.Equal(1, BlockValidatorService.ConsecutiveTxFailures);
                clock.Now += 60_000;
                for (var i = 1; i < 10; i++) Assert.False(await TakeABlock(missing));
                Assert.Single(clock.Scheduled);
            }
            finally { Globals.CanonicalInputHeight = prior; }
        }

        [Fact]
        public async Task CheckingABlockWithoutTakingItPreservesTheWaitForRecovery()
        {
            await Start();
            await TakeBlocks(1);
            using var clock = new RecoveryClock { Now = 123 };
            var missing = PaymentForRecovery(NewKey());
            for (var i = 0; i < 10; i++) Assert.False(await TakeABlock(missing));
            Assert.Empty(clock.Scheduled);
            clock.Now += 59_999;
            var good = BlockOf(Signers[0]);
            Globals.CasterApprovedBlockHashDict[good.Height] = good.Hash;
            Assert.True(await BlockValidatorService.ValidateBlock(good, false, validateOnly: true));
            Assert.Equal(10, BlockValidatorService.ConsecutiveTxFailures);
            Assert.Equal(123, BlockValidatorService.FirstTxFailureAt);
            clock.Now++;
            Assert.False(await TakeABlock(missing));
            Assert.Single(clock.Scheduled);
        }

        [Fact]
        public async Task AfterAMinuteTheTenthRefusalIsStillNeeded()
        {
            await Start();
            await TakeBlocks(1);
            using var clock = new RecoveryClock();
            var missing = PaymentForRecovery(NewKey());
            Assert.False(await TakeABlock(missing));
            clock.Now += 60_000;
            for (var i = 1; i < 9; i++) Assert.False(await TakeABlock(missing));
            Assert.Empty(clock.Scheduled);
            Assert.False(await TakeABlock(missing));
            Assert.Single(clock.Scheduled);
        }
    }
}
