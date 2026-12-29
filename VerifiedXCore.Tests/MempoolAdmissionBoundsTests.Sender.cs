using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Tests
{
    public partial class MempoolAdmissionBoundsTests
    {
        private void WaitingForSender(int count, string data = "{}", TransactionType kind = TransactionType.SC_TX, string? address = null)
        {
            var rows = Enumerable.Range(0, count).Select(i => new Transaction
            {
                Hash = Guid.NewGuid().ToString("N"), Signature = "signature", FromAddress = address ?? _sender.Address,
                ToAddress = _receiver.Address, Timestamp = TimeUtil.GetTime(), TransactionType = kind,
                Amount = 0, Fee = 0.00001M, Nonce = i, TransactionRating = TransactionRating.B, Data = data,
            }).ToArray();
            Assert.Equal(count, TransactionData.GetPool().InsertBulk(rows));
            MempoolEvictionUtility.InvalidateAdmissionStats();
        }

        [Fact]
        public async Task SenderRoom_ConcurrentAdmissionsShareOneLastPlace()
        {
            var pool = TransactionData.GetPool();
            WaitingForSender(149);
            var candidates = Enumerable.Range(1, 25).Select(i => Send(i / 10M, TransactionRating.B)).ToList();
            var start = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var attempts = candidates.Select(async tx =>
            {
                await start.Task;
                var admitted = MempoolEvictionUtility.TryAdmitAndInsert(tx, pool, out var reason);
                return (admitted, reason);
            }).ToArray();
            start.SetResult(true);
            var results = await Task.WhenAll(attempts);
            Assert.Single(results.Where(r => r.admitted));
            Assert.All(results.Where(r => !r.admitted), r => Assert.Contains("150", r.reason));
            Assert.Equal(150, PoolCount());
        }

        [Fact]
        public void SenderRoom_VotesAreCountedApartAndSharedSendersHaveTheirOwnRules()
        {
            var pool = TransactionData.GetPool();
            WaitingForSender(150);
            var tx = Send(1M);
            foreach (var type in new[] { TransactionType.VOTE, TransactionType.VOTE_TOPIC, TransactionType.VBTC_V2_WITHDRAWAL_VOTE,
                TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, TransactionType.VBTC_V2_VALIDATOR_REGISTER, TransactionType.VBTC_V2_VALIDATOR_EXIT,
                TransactionType.VALIDATOR_EVIDENCE, TransactionType.FINALITY_VOTES, TransactionType.VBTC_V2_PAYMENT_BOOKED,
                TransactionType.VFX_PRIVATE_TRANSFER, TransactionType.VBTC_V2_UNSHIELD, TransactionType.VBTC_V2_BRIDGE_EXIT_CONTROL,
                TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK })
            {
                tx.TransactionType = type;
                Assert.Null(SenderWaitingLimit.Refusal(tx, pool));
            }
            WaitingForSender(25, kind: TransactionType.VOTE);
            WaitingForSender(25, kind: TransactionType.VBTC_V2_WITHDRAWAL_VOTE);
            tx.TransactionType = TransactionType.VOTE_TOPIC;
            Assert.Contains("50 votes", SenderWaitingLimit.Refusal(tx, pool));
        }

        [Fact]
        public void SenderRoom_RowsWithTheirOwnLimitsLeaveTheOrdinaryPlacesFree()
        {
            WaitingForSender(50, kind: TransactionType.VOTE);
            WaitingForSender(151, kind: TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK);
            WaitingForSender(149, kind: TransactionType.VFX_SHIELD);
            var tx = Send(1M, TransactionRating.B);
            var pool = TransactionData.GetPool();
            Assert.Null(SenderWaitingLimit.Refusal(tx, pool));
            Assert.True(MempoolEvictionUtility.TryAdmitAndInsert(tx, pool, out var reason), reason);
            Assert.Contains("150", SenderWaitingLimit.Refusal(Send(2M), pool));
        }

        [Fact]
        public void SenderRoom_TheSizeIsTheSameAfterInsertionAndReopening()
        {
            var pool = TransactionData.GetPool();
            var tx = Send(1M, TransactionRating.B, "[\"界\"]");
            var charge = SenderWaitingLimit.Measure(tx);
            Assert.True(MempoolEvictionUtility.TryAdmitAndInsert(tx, pool, out var reason), reason);
            Assert.Equal(charge, SenderWaitingLimit.Measure(pool.FindById(tx.Id)));
            var next = Send(2M, TransactionRating.B);
            var before = SenderWaitingLimit.WholeReadsForTests;
            Assert.Null(SenderWaitingLimit.Refusal(next, pool));
            Assert.Equal(before, SenderWaitingLimit.WholeReadsForTests);
            DbContext.CloseDB();
            SenderWaitingLimit.KeepOnly(Array.Empty<string>());
            DbContext.Initialize();
            pool = TransactionData.GetPool();
            Assert.Equal(charge, SenderWaitingLimit.Measure(pool.FindById(tx.Id)));
            Assert.Null(SenderWaitingLimit.Refusal(next, pool));
            Assert.Null(SenderWaitingLimit.Refusal(next, pool));
            Assert.Equal(before + 1, SenderWaitingLimit.WholeReadsForTests);
        }

        [Theory]
        [InlineData(150)]
        [InlineData(175)]
        [InlineData(200)]
        [InlineData(1_000)]
        [InlineData(5_000)]
        public async Task SenderRoom_ThePeerStopsAfterCountingTheLastPlace(int waiting)
        {
            WaitingForSender(waiting);
            var tx = Send(1M);
            var whole = SenderWaitingLimit.WholeReadsForTests;
            var before = TransactionData.WaitingRowsReadForTests;
            var result = await TransactionData.AdmitReceived(tx, TransactionData.GetPool());
            Assert.True(result.Stands);
            Assert.False(result.Admitted);
            Assert.Contains("150", result.Why);
            Assert.Equal(150, TransactionData.WaitingRowsReadForTests - before);
            Assert.Equal(whole, SenderWaitingLimit.WholeReadsForTests);
            Assert.Equal(waiting, PoolCount());
        }

        [Fact]
        public async Task SenderRoom_TheRawRouteChecksBeforeVerification_AndTheLocalSendBeforeRating()
        {
            WaitingForSender(150);
            var tx = Send(1M);
            var verified = false;
            var result = await TransactionData.AdmitSubmitted(tx, () =>
            {
                verified = true;
                return Task.FromResult<string?>(null);
            });
            Assert.False(verified);
            Assert.False(result.Added);
            Assert.Contains("150", result.Refused);
            Assert.False(await TransactionData.AddToPool(tx));
            Assert.Null(tx.TransactionRating);
            Assert.Equal(150, PoolCount());
        }

        [Fact]
        public void SenderRoom_TheLastPlaceIsTakenOnce_AndIsFreeWhenTheTransactionLeaves()
        {
            var pool = TransactionData.GetPool();
            WaitingForSender(149, kind: TransactionType.VBTC_V2_WITHDRAWAL_REQUEST);
            WaitingForSender(10, address: _receiver.Address);
            var first = Send(1M, TransactionRating.B);
            var next = Send(2M, TransactionRating.B);
            Assert.True(MempoolEvictionUtility.TryAdmitAndInsert(first, pool, out var why), why);
            Assert.True(MempoolEvictionUtility.TryAdmitAndInsert(first, pool, out why), why);
            Assert.False(MempoolEvictionUtility.TryAdmitAndInsert(next, pool, out why));
            Assert.Contains("150", why);
            Assert.True(pool.Delete(first.Id));
            Assert.True(MempoolEvictionUtility.TryAdmitAndInsert(next, pool, out why), why);
        }

        [Fact]
        public void SenderRoom_MixedPaymentsLeaveRoomForARequestAndACancel()
        {
            var pool = TransactionData.GetPool();
            WaitingForSender(51, kind: TransactionType.TX);
            WaitingForSender(50, kind: TransactionType.VBTC_V2_TRANSFER);
            foreach (var kind in new[] { TransactionType.VBTC_V2_WITHDRAWAL_REQUEST, TransactionType.VBTC_V2_WITHDRAWAL_CANCEL })
            {
                var tx = new Transaction
                {
                    Hash = Guid.NewGuid().ToString("N"), FromAddress = _sender.Address, ToAddress = _receiver.Address,
                    TransactionType = kind, Timestamp = TimeUtil.GetTime(), Fee = 0.0001M, Data = "{}", TransactionRating = TransactionRating.A,
                };
                Assert.True(MempoolEvictionUtility.TryAdmitAndInsert(tx, pool, out var why), why);
            }
            Assert.Equal(103, pool.Count());
        }

        [Fact]
        public async Task SenderRoom_ARepeatedDeliveryAtTheLimitKeepsTheFirstCopy()
        {
            var pool = TransactionData.GetPool();
            WaitingForSender(149);
            var first = Send(1M, TransactionRating.B);
            Assert.True(MempoolEvictionUtility.TryAdmitAndInsert(first, pool, out var why), why);
            var answer = await TransactionData.AdmitReceived(first, pool);
            Assert.True(answer.Stands && answer.Admitted, answer.Why);
            var verified = false;
            var submitted = await TransactionData.AdmitSubmitted(first, () =>
            {
                verified = true;
                return Task.FromResult<string?>(null);
            });
            Assert.False(verified);
            Assert.False(submitted.Added);
            Assert.Null(submitted.Refused);
            Assert.Equal(150, pool.Count());
            Assert.Equal(first.Id, pool.FindOne(x => x.Hash == first.Hash).Id);
        }

        [Theory]
        [InlineData(100, true)]
        [InlineData(120, false)]
        [InlineData(110, true)]
        [InlineData(111, false)]
        public void SenderRoom_AGroupOfFortyUsesOnlyNewPlaces(int waiting, bool fits)
        {
            var pool = TransactionData.GetPool();
            WaitingForSender(waiting);
            var fees = Enumerable.Range(1, 40).Select(i => Send(i / 100M, TransactionRating.B)).ToList();
            Assert.Equal(fits, MempoolEvictionUtility.TryAdmitTransfersTogether(fees, pool, out var why));
            if (fits)
                Assert.True(MempoolEvictionUtility.TryAdmitTransfersTogether(fees, pool, out why), why);
            else
                Assert.Contains("150", why);
            Assert.Equal(waiting + (fits ? 40 : 0), pool.Count());
        }

        [Fact]
        public void SenderRoom_APartiallySubmittedGroupOnlyUsesTheRemainingPlaces()
        {
            var pool = TransactionData.GetPool();
            WaitingForSender(110);
            var fees = Enumerable.Range(1, 40).Select(i => Send(i / 100M, TransactionRating.B)).ToList();
            Assert.True(MempoolEvictionUtility.TryAdmitTransfersTogether(fees.Take(20).ToList(), pool, out var why), why);
            Assert.True(MempoolEvictionUtility.TryAdmitTransfersTogether(fees, pool, out why), why);
            Assert.Equal(150, pool.Count());
            Assert.All(fees, tx => Assert.True(pool.Exists(x => x.Hash == tx.Hash)));
        }

        [Theory]
        [InlineData('a', true)]
        [InlineData('界', false)]
        public void SenderRoom_ChargesTheEncodedBytesOfWaitingRows(char letter, bool fits)
        {
            WaitingForSender(10, new string(letter, 28 * 1024));
            var next = Send(1M, TransactionRating.B);
            var pool = TransactionData.GetPool();
            Assert.Equal(fits, MempoolEvictionUtility.TryAdmitAndInsert(next, pool, out var why));
            if (!fits) Assert.Contains("bytes", why);
        }
    }
}
