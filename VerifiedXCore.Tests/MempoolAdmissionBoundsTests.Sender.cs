using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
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

        [Theory]
        [InlineData(TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT)]
        [InlineData(TransactionType.VBTC_V2_VALIDATOR_EXIT)]
        [InlineData(TransactionType.VBTC_V2_WITHDRAWAL_COMPLETE)]
        [InlineData(TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC)]
        [InlineData(TransactionType.VBTC_V2_BTC_REPORT)]
        [InlineData(TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK)]
        public async Task SenderRoom_NoDebitNeedsNoWaitingSumButAReplayStillFails(TransactionType type)
        {
            WaitingForSender(150, kind: TransactionType.TX);
            var tx = Send(0M, fee: 0M);
            tx.TransactionType = type;
            tx.Build();
            var before = TransactionData.WaitingRowsReadForTests;
            Assert.Null(TransactionData.PendingOverspendReason(tx));
            Assert.False(await TransactionData.DoubleSpendReplayCheck(tx));
            Assert.True(Globals.MemBlocks.TryAdd(tx.Hash, 1));
            try { Assert.True(await TransactionData.DoubleSpendReplayCheck(tx)); }
            finally { Globals.MemBlocks.TryRemove(tx.Hash, out _); }
            Assert.Equal(before, TransactionData.WaitingRowsReadForTests);
        }

        [Theory]
        [InlineData(TransactionType.TX, 1, 0)]
        [InlineData(TransactionType.TX, 0, 1)]
        [InlineData(TransactionType.VBTC_V2_TRANSFER, 0, 0)]
        [InlineData(TransactionType.VBTC_V2_PAYMENT_BOOKED, 0, 0)]
        [InlineData(TransactionType.NFT_BURN, 0, 0)]
        public async Task SenderRoom_AChargeOrPossibleLedgerStepStillReadsWaitingRows(TransactionType type, int amount, int fee)
        {
            WaitingForSender(2, kind: TransactionType.TX);
            var tx = Send(amount, fee: fee, data: "{}");
            tx.TransactionType = type;
            tx.Build();
            var before = TransactionData.WaitingRowsReadForTests;
            TransactionData.PendingOverspendReason(tx);
            Assert.True(TransactionData.WaitingRowsReadForTests >= before + 2);
            before = TransactionData.WaitingRowsReadForTests;
            await TransactionData.DoubleSpendReplayCheck(tx);
            Assert.True(TransactionData.WaitingRowsReadForTests >= before + 2);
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

        [Theory]
        [InlineData(false, 0, false)]
        [InlineData(false, 1, false)]
        [InlineData(true, 0, false)]
        [InlineData(true, 0, true)]
        [InlineData(true, 1, false)]
        [InlineData(true, 1, true)]
        public void SenderRoom_ExactBytesAndOneOverAcrossReopenAndExpiry(bool group, int excess, bool firstAlreadyWaiting)
        {
            var pool = TransactionData.GetPool();
            var next = Send(1M, TransactionRating.B, "");
            var entering = group ? new[] { next, Send(2M, TransactionRating.B, "[\"界\"]") } : new[] { next };
            var left = SenderWaitingLimit.MaximumBytes - entering.Sum(SenderWaitingLimit.Measure) + excess;
            WaitingForSender(26, new string('x', 28 * 1024));
            var pad = new Transaction
            {
                Hash = Guid.NewGuid().ToString("N"), FromAddress = _sender.Address, ToAddress = _receiver.Address,
                Timestamp = TimeUtil.GetTime() - Globals.MaxTxAgeSeconds - 1, TransactionType = TransactionType.SC_TX,
                Signature = "signature", Data = "x", Fee = 0.00001M, Nonce = 26,
            };
            var chars = 1 + left - pool.FindAll().Sum(SenderWaitingLimit.Measure) - SenderWaitingLimit.Measure(pad);
            Assert.InRange(chars, 1, 30 * 1024);
            pad.Data = new string('x', chars);
            pool.Insert(pad);
            Assert.Equal(left, pool.FindAll().Sum(SenderWaitingLimit.Measure));

            if (firstAlreadyWaiting)
                Assert.True(MempoolEvictionUtility.TryAdmitAndInsert(next, pool, out var firstReason), firstReason);
            var already = firstAlreadyWaiting ? 1 : 0;
            var alreadyCharged = firstAlreadyWaiting ? SenderWaitingLimit.Measure(next) : 0;

            bool Admit(out string why) => group
                ? MempoolEvictionUtility.TryAdmitTransfersTogether(entering, pool, out why)
                : MempoolEvictionUtility.TryAdmitAndInsert(next, pool, out why);

            Assert.Equal(excess == 0, Admit(out var reason));
            if (excess != 0) Assert.Contains("bytes", reason);
            Assert.Equal(27 + (excess == 0 ? entering.Length : already), pool.Count());
            DbContext.CloseDB();
            SenderWaitingLimit.KeepOnly(Array.Empty<string>());
            DbContext.Initialize();
            pool = TransactionData.GetPool();
            Assert.Equal(excess == 0, Admit(out reason));
            if (excess != 0) Assert.Contains("bytes", reason);
            Assert.Equal(27 + (excess == 0 ? entering.Length : already), pool.Count());
            Assert.Equal(excess == 0 ? SenderWaitingLimit.MaximumBytes : left + alreadyCharged, pool.FindAll().Sum(SenderWaitingLimit.Measure));

            MempoolEvictionUtility.CleanupMempool();
            Assert.False(pool.Exists(x => x.Hash == pad.Hash));
            Assert.True(Admit(out reason), reason);
            Assert.Equal(26 + entering.Length, pool.Count());
            Assert.All(entering, tx => Assert.Single(pool.Find(x => x.Hash == tx.Hash)));
        }

        [Theory]
        [InlineData("[\"界\"]")]
        [InlineData("")]
        [InlineData(" ")]
        public void SenderRoom_TheSizeIsTheSameAfterInsertionAndReopening(string data)
        {
            var pool = TransactionData.GetPool();
            var tx = Send(1M, TransactionRating.B, data);
            var charge = SenderWaitingLimit.Measure(tx);
            Assert.Equal(data, tx.Data);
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

        [Theory]
        [InlineData(false, false)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public async Task SenderRoom_ARefusedLocalSendRecordsNothing(bool reserve, bool validating)
        {
            var prior = Globals.ValidatorAddress;
            try
            {
                Globals.ValidatorAddress = validating ? _sender.Address : "";
                WaitingForSender(SenderWaitingLimit.Places);
                var tx = Send(1M);
                tx.TransactionStatus = TransactionStatus.Pending;
                if (reserve)
                {
                    var account = new ReserveAccount
                    {
                        Address = _sender.Address, PublicKey = _sender.Pub, RecoveryAddress = _receiver.Address,
                        AvailableBalance = 100M, LockedBalance = 2M,
                    };
                    await ReserveAccount.SaveReserveAccount(account);
                    Assert.False(await WalletService.SendReserveTransaction(tx, account, onlyIfPooled: true));
                    var refusal = await Assert.ThrowsAsync<InvalidOperationException>(() => WalletService.SendReserveTransaction(tx, account));
                    Assert.True(TransactionData.IsMempoolRefusal(refusal.Message));
                    var saved = ReserveAccount.GetReserveAccountSingle(account.Address)!;
                    Assert.Equal(100M, saved.AvailableBalance);
                    Assert.Equal(2M, saved.LockedBalance);
                }
                else
                {
                    var account = new Account { Address = _sender.Address, PublicKey = _sender.Pub, Balance = 100M, IsValidating = validating };
                    AccountData.GetAccounts().Insert(account);
                    var refusal = await Assert.ThrowsAsync<InvalidOperationException>(() => WalletService.SendTransaction(tx, account));
                    Assert.True(TransactionData.IsMempoolRefusal(refusal.Message));
                    var saved = AccountData.GetSingleAccount(account.Address)!;
                    Assert.Equal(100M, saved.Balance);
                    Assert.Equal(validating, saved.IsValidating);
                }
                Assert.False(TransactionData.GetAll().Exists(x => x.Hash == tx.Hash));
                Assert.False(TransactionData.GetPool().Exists(x => x.Hash == tx.Hash));
                Assert.Equal(SenderWaitingLimit.Places, PoolCount());
            }
            finally { Globals.ValidatorAddress = prior; }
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

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task SenderRoom_ARetrySeesTheLastPlaceTakenBeforeJudgingAgain(bool peer)
        {
            var pool = TransactionData.GetPool();
            var tx = Send(1M);
            var judged = 0;
            var arrivals = 0;
            void FillOnce()
            {
                Assert.Equal(1, ++arrivals);
                WaitingForSender(149);
                Assert.True(MempoolEvictionUtility.TryAdmitAndInsert(Send(2M, TransactionRating.B), pool, out var why), why);
            }

            try
            {
                if (peer)
                {
                    TransactionData.BeforeReceivedComparedForTests = () => judged++;
                    TransactionData.BeforeReceivedAdmittedForTests = FillOnce;
                    var result = await TransactionData.AdmitReceived(tx, pool);
                    Assert.False(result.Admitted);
                    Assert.Contains("150", result.Why);
                }
                else
                {
                    TransactionData.BeforeSubmittedAdmittedForTests = FillOnce;
                    var result = await TransactionData.AdmitSubmitted(tx, () =>
                    {
                        judged++;
                        return Task.FromResult<string?>(null);
                    });
                    Assert.False(result.Added);
                    Assert.Contains("150", result.Refused);
                }
            }
            finally
            {
                TransactionData.BeforeReceivedComparedForTests = null;
                TransactionData.BeforeReceivedAdmittedForTests = null;
                TransactionData.BeforeSubmittedAdmittedForTests = null;
            }
            Assert.Equal(1, arrivals);
            Assert.Equal(1, judged);
            Assert.Equal(150, pool.Count());
            Assert.False(pool.Exists(x => x.Hash == tx.Hash));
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
