using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore;
using VerifiedXCore.Controllers;
using VerifiedXCore.Data;
using VerifiedXCore.EllipticCurve;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Every path that puts a transaction into the mempool applies the same admission bounds (fee floor, entry and size
    /// caps), and the node rates a submitted transaction itself.
    /// </summary>
    [Collection("DbContextSequential")]
    public class MempoolAdmissionBoundsTests : IDisposable
    {
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath;
        private readonly Block _priorLastBlock;
                private readonly (PrivateKey Key, string Pub, string Address) _sender = NewKey();
        private readonly (PrivateKey Key, string Pub, string Address) _receiver = NewKey();

        public MempoolAdmissionBoundsTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"mab_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            _priorCustomPath = Globals.CustomPath;
            _priorLastBlock = Globals.LastBlock;
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
            MempoolEvictionUtility.InvalidateAdmissionStats();
            Globals.LastBlock = new Block { Height = 100 };
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = _sender.Address, Balance = 100M, Nonce = 0 });
        }

        public void Dispose()
        {
            try { DbContext.CloseDB(); } catch { }
            Globals.LastBlock = _priorLastBlock;
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private static (PrivateKey, string, string) NewKey()
        {
            var key = new PrivateKey("secp256k1");
            var pub = "04" + Convert.ToHexString(key.publicKey().toString()).ToLowerInvariant();
            return (key, pub, AccountData.GetHumanAddress(pub));
        }

        private Transaction Send(decimal amount, TransactionRating? claimedRating = null, string data = "[\"memo\"]", decimal? fee = null)
        {
            var tx = new Transaction
            {
                Timestamp = TimeUtil.GetTime(),
                FromAddress = _sender.Address,
                ToAddress = _receiver.Address,
                Amount = amount.ToNormalizeDecimal(),
                Fee = 0,
                Nonce = 0,
                TransactionType = TransactionType.TX,
                Data = data,
            };
            tx.Fee = fee ?? FeeCalcService.CalculateTXFee(tx);
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, _sender.Key, _sender.Pub);
            tx.TransactionRating = claimedRating;
            return tx;
        }

        /// <summary>Submits the way a wallet does: Data as a JSON value, which the controller re-serialises.</summary>
        private static async Task<JObject> Submit(Transaction tx)
        {
            var body = JObject.Parse(JsonConvert.SerializeObject(tx));
            body["Data"] = JToken.Parse(tx.Data!);
            return JObject.Parse(await new TXV1Controller().SendRawTransaction(body));
        }

        private static int PoolCount() => TransactionData.GetPool().Count();

        /// <summary>A 2.6 KB transfer whose fee clears VerifyTX's flat minimum but not the mempool's per-KB floor.</summary>
        private Transaction UnderFloor() => Send(1M, data: JsonConvert.SerializeObject(new[] { new string('a', 2048) }), fee: 0.0000031M);

        [Fact]
        public async Task SendRawTransaction_RefusesAFeeBelowTheMempoolFloor()
        {
            var tx = UnderFloor();
            Assert.True((await TransactionValidatorService.VerifyTX(tx)).Item1);

            var result = await Submit(tx);
            Assert.Equal("Fail", (string?)result["Result"]);
            Assert.Equal(0, PoolCount());
        }

        [Fact]
        public async Task SendRawTransaction_IgnoresARatingSuppliedByTheCaller()
        {
            var result = await Submit(Send(1M, claimedRating: TransactionRating.A));
            Assert.True((string?)result["Result"] == "Success", result.ToString(Formatting.None));
            var stored = TransactionData.GetPool().FindAll().Single();
            Assert.Equal(await TransactionRatingService.GetTransactionRating(stored), stored.TransactionRating);
        }

        [Fact]
        public async Task SendRawTransaction_AdmitsANormalTransaction()
        {
            var result = await Submit(Send(1M));
            Assert.True((string?)result["Result"] == "Success", result.ToString(Formatting.None));
            Assert.Equal(1, PoolCount());
        }

        /// <summary>
        /// While the disk does not keep up with the pool nothing that is sent to this node enters it, and its sender is told why. One
        /// that is in it already stays there, and this node's own transactions, which it makes itself, still enter.
        /// </summary>
        [Fact]
        public async Task WhileTheDiskIsFarBehind_NothingSentIsAdmitted_AndTheSenderIsTold()
        {
            var prior = StoreCheckpoint.MostPages;
            var (first, second) = (Send(1M, TransactionRating.A), Send(2M, TransactionRating.A));
            var pool = TransactionData.GetPool();
            Assert.True(MempoolEvictionUtility.TryAdmitAndInsert(first, pool));
            try
            {
                StoreCheckpoint.MostPages = 0;                       // any log is too long
                Assert.True(MempoolEvictionUtility.TryAdmitAndInsert(first, pool, out _));
                Assert.False(MempoolEvictionUtility.TryAdmitAndInsert(second, pool, out var reason));
                Assert.Contains(StoreCheckpoint.FarBehind, reason);
                Assert.False(MempoolEvictionUtility.TryAdmitTransfersTogether(new[] { first, second }, pool, out reason));
                Assert.Contains(StoreCheckpoint.FarBehind, reason);
                var sent = await Submit(Send(3M));
                Assert.Equal("Fail", (string?)sent["Result"]);
                Assert.Contains(StoreCheckpoint.FarBehind, (string?)sent["Message"]);
                Assert.Equal(1, PoolCount());
                Assert.True(await TransactionData.AddToPool(second));
            }
            finally { StoreCheckpoint.MostPages = prior; }
            Assert.True(MempoolEvictionUtility.TryAdmitAndInsert(Send(4M, TransactionRating.A), pool));
        }

        [Fact]
        public void CheckAdmissionBounds_RefusesAFeeBelowTheFloor_AndAdmitsANormalFee()
        {
            Assert.False(MempoolEvictionUtility.CheckAdmissionBounds(UnderFloor()).admit);
            Assert.True(MempoolEvictionUtility.CheckAdmissionBounds(Send(1M)).admit);
        }

        private static void Pool(string hash, TransactionRating rating, long timestamp) =>
            TransactionData.GetPool().Insert(new Transaction { Hash = hash, FromAddress = "x", ToAddress = "y", Amount = 1M, Fee = 1M, Timestamp = timestamp, TransactionType = TransactionType.TX, TransactionRating = rating });

        private static string[] Pooled() => TransactionData.GetPool().FindAll().Select(x => x.Hash).OrderBy(x => x).ToArray();

        [Fact]
        public void EvictingForAnIncomingTx_RemovesOnlyEntriesRatedBelowIt()
        {
            Pool("a-old", TransactionRating.A, 1);
            Pool("c-old", TransactionRating.C, 1);
            Pool("c-new", TransactionRating.C, 2);

            var evicted = MempoolEvictionUtility.EvictLowestPriority(targetCount: 1, onlyRatedBelow: TransactionRating.B);
            Assert.Equal(new[] { "c-new", "c-old" }, evicted.OrderBy(x => x).ToArray());
            Assert.Equal(new[] { "a-old" }, Pooled());
        }

        [Fact]
        public void EvictingForAnIncomingTx_NeverRemovesAnEntryRatedAsWell()
        {
            Pool("c-old", TransactionRating.C, 1);
            Pool("c-new", TransactionRating.C, 2);

            Assert.Empty(MempoolEvictionUtility.EvictLowestPriority(targetCount: 1, onlyRatedBelow: TransactionRating.C));
            Assert.Equal(2, PoolCount());
        }

        [Fact]
        public void WithinOneRating_TheLatestArrivalIsEvictedFirst_WhateverItsTimestamp()
        {
            Pool("waiting", TransactionRating.C, timestamp: 2000);
            Pool("backdated", TransactionRating.C, timestamp: 1); // claims to be older than everything
            MempoolEvictionUtility.RecordArrivalForTests("waiting", DateTime.UtcNow.AddMinutes(-5));
            MempoolEvictionUtility.RecordArrivalForTests("backdated", DateTime.UtcNow);

            Assert.Equal(new[] { "backdated" }, MempoolEvictionUtility.EvictLowestPriority(targetCount: 1));
            Assert.Equal(new[] { "waiting" }, Pooled());
        }

        [Fact]
        public void AnAdmittedTransaction_IsInsertedAndCountedTogether_ARefusedOneNeither()
        {
            var before = MempoolEvictionUtility.GetAdmissionStats().sizeBytes;
            var tx = Send(1M);
            Assert.True(MempoolEvictionUtility.TryAdmitAndInsert(tx, TransactionData.GetPool()));
            // Still inside the cache window: the inserted bytes are already counted.
            var afterAdmit = MempoolEvictionUtility.GetAdmissionStats();
            Assert.Equal(before + MempoolEvictionUtility.CalculateTransactionSize(tx), afterAdmit.sizeBytes);
            Assert.Equal(1, PoolCount());

            Assert.False(MempoolEvictionUtility.TryAdmitAndInsert(UnderFloor(), TransactionData.GetPool()));
            Assert.Equal(afterAdmit.sizeBytes, MempoolEvictionUtility.GetAdmissionStats().sizeBytes);
            Assert.Equal(1, PoolCount());
        }

        [Fact]
        public void ASecondDeliveryOfAPooledTransaction_IsAlreadyAdmitted_AndTheFirstCopyStays()
        {
            var tx = Send(1M);
            Assert.True(MempoolEvictionUtility.TryAdmitAndInsert(tx, TransactionData.GetPool()));
            var counted = MempoolEvictionUtility.GetAdmissionStats().sizeBytes;

            // Two handlers can both pass their "not pooled" check; the later one reaches admission with the same transaction.
            var again = JsonConvert.DeserializeObject<Transaction>(JsonConvert.SerializeObject(tx))!;
            Assert.True(MempoolEvictionUtility.TryAdmitAndInsert(again, TransactionData.GetPool(), out var reason));
            Assert.Equal("", reason);

            Assert.Equal(1, PoolCount());
            Assert.Equal(tx.Hash, TransactionData.GetPool().FindAll().Single().Hash);
            Assert.Equal(counted, MempoolEvictionUtility.GetAdmissionStats().sizeBytes); // not counted twice
        }

        [Fact]
        public void ACopyWithTheSameHashButAnotherSignature_IsRefused_AndThePooledOneStays()
        {
            var tx = Send(1M);
            Assert.True(MempoolEvictionUtility.TryAdmitAndInsert(tx, TransactionData.GetPool()));

            var forged = JsonConvert.DeserializeObject<Transaction>(JsonConvert.SerializeObject(tx))!;
            forged.Signature = "not-the-signature";
            Assert.False(MempoolEvictionUtility.TryAdmitAndInsert(forged, TransactionData.GetPool()));

            var recased = JsonConvert.DeserializeObject<Transaction>(JsonConvert.SerializeObject(tx))!;
            recased.Hash = Flip(tx.Hash);
            Assert.False(MempoolEvictionUtility.TryAdmitAndInsert(recased, TransactionData.GetPool()));

            Assert.Equal(tx.Signature, TransactionData.GetPool().FindAll().Single().Signature);
        }

        [Fact]
        public void ARefusedCopyThatDiffersFromThePooledTransaction_RemovesNothing()
        {
            var tx = Send(1M);
            Assert.True(MempoolEvictionUtility.TryAdmitAndInsert(tx, TransactionData.GetPool()));

            // Same hash and signature, other content: it fails validation, and its refusal is not the pooled transaction's.
            var altered = JsonConvert.DeserializeObject<Transaction>(JsonConvert.SerializeObject(tx))!;
            altered.Amount = 2M;
            Assert.Equal(0, TransactionData.RemoveRefusedFromPool(TransactionData.GetPool(), altered));

            Assert.Equal(tx.Hash, TransactionData.GetPool().FindAll().Single().Hash);
        }

        [Fact]
        public void ARefusedCopyWithTheSameConcatenatedFields_SplitDifferently_RemovesNothing()
        {
            var tx = Send(1M, data: null!);
            tx.UnlockTime = 1792235000;
            Assert.True(MempoolEvictionUtility.TryAdmitAndInsert(tx, TransactionData.GetPool()));

            var resplit = JsonConvert.DeserializeObject<Transaction>(JsonConvert.SerializeObject(tx))!;
            resplit.Data = "1";
            resplit.UnlockTime = 792235000;
            Assert.Equal(tx.GetHashPreimage(), resplit.GetHashPreimage());
            Assert.Equal(0, TransactionData.RemoveRefusedFromPool(TransactionData.GetPool(), resplit));

            Assert.Equal(1, PoolCount());
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void ARefusedCopyWhoseSignatureOrHashDiffersOnlyInCase_RemovesNothing(bool signature)
        {
            var tx = Send(1M);
            Assert.True(MempoolEvictionUtility.TryAdmitAndInsert(tx, TransactionData.GetPool()));

            var recased = JsonConvert.DeserializeObject<Transaction>(JsonConvert.SerializeObject(tx))!;
            if (signature) recased.Signature = Flip(tx.Signature);
            else recased.Hash = Flip(tx.Hash);
            Assert.Equal(0, TransactionData.RemoveRefusedFromPool(TransactionData.GetPool(), recased));

            Assert.Equal(1, PoolCount());
        }

        private static string Flip(string s) => new string(s.Select(c => char.IsUpper(c) ? char.ToLowerInvariant(c) : char.ToUpperInvariant(c)).ToArray());

        [Fact]
        public void ARefusedCopyIdenticalToThePooledTransaction_RemovesIt()
        {
            var tx = Send(1M);
            Assert.True(MempoolEvictionUtility.TryAdmitAndInsert(tx, TransactionData.GetPool()));

            var same = JsonConvert.DeserializeObject<Transaction>(JsonConvert.SerializeObject(tx))!;
            Assert.Equal(1, TransactionData.RemoveRefusedFromPool(TransactionData.GetPool(), same));
            Assert.Equal(0, PoolCount());
        }

        [Fact]
        public void EvictionThatCannotMakeRoom_EvictsNothing()
        {
            Pool("c-old", TransactionRating.C, 1);
            Pool("c-new", TransactionRating.C, 2);

            var evicted = MempoolEvictionUtility.EvictLowestPriority(1, -1, TransactionRating.A, null, out var freed,
                mustFitBytes: Globals.MaxMempoolSizeBytes + 1);
            Assert.Empty(evicted);
            Assert.Equal(0, freed);
            Assert.Equal(2, PoolCount());
        }

        [Fact]
        public void AFullPoolWithNothingRatedBelow_RefusesAndStopsScanningForAWhile()
        {
            var pool = TransactionData.GetPool();
            pool.InsertBulk(Enumerable.Range(0, Globals.MaxMempoolEntries).Select(i => new Transaction
            {
                Hash = $"a{i}", FromAddress = "x", ToAddress = "y", Amount = 1M, Fee = 1M, Timestamp = i,
                TransactionType = TransactionType.TX, TransactionRating = TransactionRating.A,
            }));
            MempoolEvictionUtility.InvalidateAdmissionStats();
            var tx = Send(1M);
            tx.TransactionRating = TransactionRating.C;

            Assert.False(MempoolEvictionUtility.CheckAdmissionBounds(tx).admit);
            Assert.Equal(Globals.MaxMempoolEntries, PoolCount()); // nothing rated as well or better was evicted
            Assert.True(MempoolEvictionUtility.RefusingWithoutScanFor(TransactionRating.C));
            Assert.True(MempoolEvictionUtility.RefusingWithoutScanFor(TransactionRating.D));
            Assert.False(MempoolEvictionUtility.RefusingWithoutScanFor(TransactionRating.B)); // a better rating still gets a look
            Assert.False(MempoolEvictionUtility.CheckAdmissionBounds(tx).admit);
        }

        [Fact]
        public void AdmissionStats_CountIsExact_EvenWhileTheSizeIsCached()
        {
            var before = MempoolEvictionUtility.GetAdmissionStats();
            Pool("one", TransactionRating.C, 1);
            Pool("two", TransactionRating.C, 2);
            var after = MempoolEvictionUtility.GetAdmissionStats();
            Assert.Equal(before.count + 2, after.count);

            MempoolEvictionUtility.InvalidateAdmissionStats();
            Assert.Equal(MempoolEvictionUtility.GetMempoolStats(), MempoolEvictionUtility.GetAdmissionStats());
        }

        private static Transaction OfType(TransactionType type, decimal fee) => new Transaction
        {
            Hash = Guid.NewGuid().ToString("N"), FromAddress = "x", ToAddress = "y", Amount = 0M, Fee = fee, Timestamp = 1,
            TransactionType = type, Data = JsonConvert.SerializeObject(new[] { new string('d', 4096) }),
        };

        [Theory]
        [InlineData(TransactionType.FTKN_TX)]
        [InlineData(TransactionType.NFT_TX)]
        [InlineData(TransactionType.SC_MINT)]
        [InlineData(TransactionType.VBTC_V2_TRANSFER)]
        public void TheFeeFloor_AppliesToTypesWithoutAFixedFeeOfTheirOwn(TransactionType type)
        {
            Assert.False(MempoolEvictionUtility.ValidateMinimumFee(OfType(type, 0.000003M)).isValid);
            var paid = OfType(type, 0M);
            paid.Fee = FeeCalcService.CalculateTXFee(paid);
            Assert.True(MempoolEvictionUtility.ValidateMinimumFee(paid).isValid);
        }

        [Theory]
        [InlineData(TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT)]
        [InlineData(TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC)]
        [InlineData(TransactionType.TKNZ_WD_ARB)]
        [InlineData(TransactionType.ADNR)]
        [InlineData(TransactionType.VOTE_TOPIC)]
        [InlineData(TransactionType.DSTR)]
        [InlineData(TransactionType.VFX_PRIVATE_TRANSFER)]
        [InlineData(TransactionType.VBTC_V2_BTC_REPORT)]
        public void TheFeeFloor_LeavesFeeFreeAndFixedFeeTypesAlone(TransactionType type)
        {
            Assert.True(MempoolEvictionUtility.ValidateMinimumFee(OfType(type, 0M)).isValid);
        }

        [Fact]
        public void Eviction_RemovesUntilBothTargetsAreMet_AsPlanned()
        {
            // Three entries; the count target alone is met after one eviction, the size target only after all three.
            Pool("c1", TransactionRating.C, 1);
            Pool("c2", TransactionRating.C, 2);
            Pool("c3", TransactionRating.C, 3);
            var total = TransactionData.GetPool().FindAll().Sum(MempoolEvictionUtility.CalculateTransactionSize);

            var evicted = MempoolEvictionUtility.EvictLowestPriority(targetCount: 2, targetSize: 1);
            Assert.Equal(3, evicted.Count);
            Assert.Equal(0, PoolCount());
            Assert.True(total > 1);
        }

        [Fact]
        public void TransferRating_ReadsTheSendersRowsFromThePool_AndStillFailsAFlood()
        {
            for (var i = 0; i < 60; i++)
                TransactionData.GetPool().Insert(new Transaction { Hash = $"f{i}", FromAddress = _sender.Address, ToAddress = "y", Amount = 1M, Fee = 1M, Timestamp = i, TransactionType = TransactionType.TX, TransactionRating = TransactionRating.A });
            var rating = TransactionRatingService.GetTransactionRating(Send(1M)).GetAwaiter().GetResult();
            Assert.Equal(TransactionRating.F, rating);
            Assert.All(TransactionData.GetPool().Find(x => x.FromAddress == _sender.Address), x => Assert.Equal(TransactionRating.E, x.TransactionRating));
        }

        private static void FillPool(TransactionRating rating, TransactionType type = TransactionType.TX, string? data = null, Func<int, string>? sender = null)
        {
            TransactionData.GetPool().InsertBulk(Enumerable.Range(0, Globals.MaxMempoolEntries).Select(i => new Transaction
            {
                Hash = $"full{i}", FromAddress = sender?.Invoke(i) ?? "x", ToAddress = "y", Amount = 1M, Fee = 1M, Timestamp = i,
                TransactionType = type, Data = data, TransactionRating = rating,
            }));
            MempoolEvictionUtility.InvalidateAdmissionStats();
        }

        /// <summary>
        /// A sender's transfers that are to be mined all or not at all enter a pool with room for all of them, or that makes it from transactions
        /// rated below them; else none does, and nothing leaves for them. A pool without room for all of them still takes one.
        /// </summary>
        [Theory]
        [InlineData(5, TransactionRating.A, true)]
        [InlineData(4, TransactionRating.A, false)]
        [InlineData(4, TransactionRating.E, true)]
        public void TransfersAdmittedTogether_AllEnter_OrNone(int room, TransactionRating others, bool enter)
        {
            FillPool(others);
            var pool = TransactionData.GetPool();
            for (var i = 0; i < room; i++) { var hash = $"full{i}"; Assert.Equal(1, pool.DeleteManySafe(x => x.Hash == hash)); }
            MempoolEvictionUtility.InvalidateAdmissionStats();
            var transfers = Enumerable.Range(1, 5).Select(i => Send(i, TransactionRating.D)).ToList();

            Assert.Equal(enter, MempoolEvictionUtility.TryAdmitTransfersTogether(transfers, pool, out var reason));

            Assert.Equal(enter, reason == "");
            Assert.Equal(enter ? 5 : 0, pool.Count(x => x.FromAddress == _sender.Address));
            if (others == TransactionRating.A) Assert.Equal(Globals.MaxMempoolEntries - room + (enter ? 5 : 0), PoolCount());
            else Assert.InRange(PoolCount(), Globals.MaxMempoolEntries * 0.9, Globals.MaxMempoolEntries);
            if (enter)
            {
                // In the order they were given, and again: they are in already.
                Assert.Equal(transfers.Select(t => t.Hash), pool.Find(x => x.FromAddress == _sender.Address).OrderBy(x => x.Id).Select(x => x.Hash));
                Assert.True(MempoolEvictionUtility.TryAdmitTransfersTogether(transfers, pool, out _));
                Assert.Equal(5, pool.Count(x => x.FromAddress == _sender.Address));
            }
            else Assert.True(MempoolEvictionUtility.TryAdmitAndInsert(transfers[0], pool, out reason), reason);
        }

        /// <summary>One of them that the pool would not take keeps the others out: below the fee floor, another's signature on a pooled one, another sender's, no plain transfer.</summary>
        [Fact]
        public void TransfersAdmittedTogether_EnterOnlyWhereEachMay()
        {
            var pool = TransactionData.GetPool();
            void Refused(Transaction second, string why)
            {
                Assert.False(MempoolEvictionUtility.TryAdmitTransfersTogether(new[] { Send(1M, TransactionRating.A), second, Send(3M, TransactionRating.A) }, pool, out var reason));
                Assert.Contains(why, reason);
                Assert.Equal(0, pool.Count(x => x.Amount == 1M || x.Amount == 3M));
            }
            Refused(UnderFloor(), "below minimum");
            var mint = Send(2M);
            mint.TransactionType = TransactionType.SC_MINT;
            Refused(mint, "plain transfers of one sender");
            var anothers = Send(2M);
            anothers.FromAddress = _receiver.Address;
            Refused(anothers, "plain transfers of one sender");
            var pooled = Send(2M, TransactionRating.A);
            Assert.True(MempoolEvictionUtility.TryAdmitAndInsert(pooled, pool));
            var twin = Send(2M);
            (twin.Hash, twin.Signature) = (pooled.Hash, "another");
            Refused(twin, "A different transaction with this hash");
        }

        private static Transaction Reserve(string function) => new Transaction
        {
            Hash = Guid.NewGuid().ToString("N"), FromAddress = "xRBXowner", ToAddress = "xRBXowner", Amount = 0M, Fee = 1M, Timestamp = 1,
            TransactionType = TransactionType.RESERVE, Data = JsonConvert.SerializeObject(new { Function = function, Hash = "pending" }),
            TransactionRating = TransactionRating.A,
        };

        [Theory]
        [InlineData("Recover()")]
        [InlineData("CallBack()")]
        public void AFullPoolOfSameRatedTransfers_StillAdmitsAReserveCallBackOrRecover(string function)
        {
            FillPool(TransactionRating.A);
            var transfer = Send(1M);
            transfer.TransactionRating = TransactionRating.A;
            Assert.False(MempoolEvictionUtility.CheckAdmissionBounds(transfer).admit); // an ordinary transfer is refused, as before
            Assert.True(MempoolEvictionUtility.RefusingWithoutScanFor(TransactionRating.A));

            var (admit, reason) = MempoolEvictionUtility.CheckAdmissionBounds(Reserve(function));

            Assert.True(admit, reason); // neither the same rating nor the no-room cache holds it out
            Assert.True(PoolCount() < Globals.MaxMempoolEntries);
        }

        [Fact]
        public void ADeadlineBoundTransaction_DoesNotDisplaceAnotherSendersProtectedOnes()
        {
            // Every sender within its protected share: nothing to displace.
            FillPool(TransactionRating.A, TransactionType.RESERVE, JsonConvert.SerializeObject(new { Function = "CallBack()", Hash = "other" }), i => $"owner{i}");

            Assert.False(MempoolEvictionUtility.CheckAdmissionBounds(Reserve("Recover()")).admit);
            Assert.Equal(Globals.MaxMempoolEntries, PoolCount());
        }

        /// <summary>
        /// A transaction with a deadline that a full pool has no room for is refused again without the pool being read again, also when
        /// two kinds of them are sent in turn. One that could displace more is looked at, and enters when it finds room; so is the one
        /// refused, once others have come into the pool.
        /// </summary>
        [Fact]
        public void ADeadlineBoundTransactionThatFindsNoRoom_IsRefusedAgainWithoutReadingThePool_AndOneThatCanMakeRoomEnters()
        {
            FillPool(TransactionRating.B, TransactionType.RESERVE, JsonConvert.SerializeObject(new { Function = "CallBack()", Hash = "other" }), i => $"owner{i}");
            var pool = TransactionData.GetPool();
            var ttl = MempoolEvictionUtility.AdmissionSizeCacheTtl;
            MempoolEvictionUtility.AdmissionSizeCacheTtl = TimeSpan.FromHours(1);
            try
            {
                Transaction CallBack(TransactionRating rating, int more = 0)
                {
                    var tx = Reserve("CallBack()");
                    (tx.TransactionRating, tx.Signature) = (rating, new string('s', more));
                    return tx;
                }
                int ReadsFor(Transaction tx, bool admitted)
                {
                    var before = MempoolEvictionUtility.WholePoolReadsForTests;
                    Assert.Equal(admitted, MempoolEvictionUtility.TryAdmitAndInsert(tx, pool, out var reason));
                    Assert.Equal(admitted ? "" : "Mempool at maximum entry capacity", reason);
                    return MempoolEvictionUtility.WholePoolReadsForTests - before;
                }
                var (large, small) = (CallBack(TransactionRating.B, 500), CallBack(TransactionRating.C));

                Assert.Equal(1, ReadsFor(large, admitted: false));
                for (var less = 499; less > 0; less -= 100)
                    Assert.Equal(0, ReadsFor(CallBack(TransactionRating.B, less), admitted: false)); // nor does a smaller one: nothing may go for it
                for (var again = 0; again < 3; again++)
                    Assert.Equal(0, ReadsFor(large, admitted: false) + ReadsFor(small, admitted: false));
                Assert.Equal(0, ReadsFor(CallBack(TransactionRating.D), admitted: false)); // another that could displace no more
                Assert.Equal(Globals.MaxMempoolEntries, PoolCount());

                Assert.Equal(1, ReadsFor(CallBack(TransactionRating.A), admitted: true));

                // The pool is full again, with ordinary ones that may go for it: the refusal of a moment ago says nothing of this pool.
                pool.InsertBulk(Enumerable.Range(0, Globals.MaxMempoolEntries - PoolCount()).Select(i => new Transaction
                {
                    Hash = $"refill{i}", FromAddress = "x", ToAddress = "y", Amount = 1M, Fee = 1M, Timestamp = i, TransactionType = TransactionType.TX, TransactionRating = TransactionRating.B,
                }));
                Assert.Equal(1, ReadsFor(large, admitted: true));
            }
            finally
            {
                MempoolEvictionUtility.AdmissionSizeCacheTtl = ttl;
                MempoolEvictionUtility.InvalidateAdmissionStats();
            }
        }

        /// <summary>A pool full by its bytes, whose one entry that may go makes room for a small one: a large one is refused, each larger or a little smaller too, with one read, and the small one enters. So does a larger one once another has left the pool, which by itself does not make room enough for it.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void ADeadlineBoundTransactionLargerThanTheRoomThatCanBeMade_IsRefusedWithoutReadingThePoolForEachSize_AndOneThatFitsEnters(bool oneLeaves)
        {
            var pool = TransactionData.GetPool();
            Transaction Waiting(string from, int bytes, TransactionType type = TransactionType.RESERVE, TransactionRating rating = TransactionRating.B) => new()
            {
                Id = LiteDB.ObjectId.NewObjectId(), Hash = $"waits-{from}", FromAddress = from, ToAddress = "y", Amount = 1M, Fee = 1M, Timestamp = 1, TransactionType = type, TransactionRating = rating,
                Data = JsonConvert.SerializeObject(new { Function = "CallBack()", Hash = "other", Pad = new string('p', bytes) }),
            };
            var filled = Enumerable.Range(0, 52).Select(i => Waiting($"owner{i}", 1_000_000)).Append(Waiting("leaves", 3_000)).Append(Waiting("payer", 2_000, TransactionType.TX, TransactionRating.D)).ToList();
            var last = Waiting("last", 0);
            filled.Add(Waiting("last", (int)(Globals.MaxMempoolSizeBytes - filled.Append(last).Sum(MempoolEvictionUtility.CalculateTransactionSize))));
            pool.InsertBulk(filled);
            // Finish the bulk setup before measuring admission at the size limit. The input
            // remains the same full pool even when its writer takes longer to catch up.
            TestStores.WaitForThePoolsWrites();
            Assert.False(StoreCheckpoint.IsFarBehind(DbContext.DB_Mempool));
            MempoolEvictionUtility.InvalidateAdmissionStats();
            var ttl = MempoolEvictionUtility.AdmissionSizeCacheTtl;
            MempoolEvictionUtility.AdmissionSizeCacheTtl = TimeSpan.FromHours(1);
            Assert.Equal(Globals.MaxMempoolSizeBytes, MempoolEvictionUtility.GetAdmissionStats().sizeBytes);
            try
            {
                int ReadsFor(int more, bool admitted)
                {
                    var tx = Reserve("CallBack()");
                    (tx.TransactionRating, tx.Signature) = (TransactionRating.B, new string('s', more));
                    var before = MempoolEvictionUtility.WholePoolReadsForTests;
                    Assert.Equal(admitted, MempoolEvictionUtility.TryAdmitAndInsert(tx, pool, out var reason));
                    Assert.True(admitted || reason.Contains("size", StringComparison.OrdinalIgnoreCase), reason);
                    return MempoolEvictionUtility.WholePoolReadsForTests - before;
                }

                Assert.Equal(1, ReadsFor(5_000, admitted: false));
                foreach (var size in new[] { 5_001, 4_999, 4_000, 3_000 })
                    Assert.Equal(0, ReadsFor(size, admitted: false));
                if (!oneLeaves) Assert.Equal(1, ReadsFor(100, admitted: true));
                else
                {
                    pool.DeleteMany(x => x.Hash == "waits-leaves");
                    MempoolEvictionUtility.AdmissionSizeCacheTtl = TimeSpan.Zero; // the pool's bytes are counted anew
                    Assert.Equal(1, ReadsFor(4_000, admitted: true));
                }
            }
            finally
            {
                MempoolEvictionUtility.AdmissionSizeCacheTtl = ttl;
                MempoolEvictionUtility.InvalidateAdmissionStats();
            }
        }

        [Fact]
        public void OneSendersCallbacksBeyondItsShare_CanBeDisplacedByAnotherOwners()
        {
            FillPool(TransactionRating.A, TransactionType.RESERVE, JsonConvert.SerializeObject(new { Function = "CallBack()", Hash = "other" }), _ => "xRBXhog");

            var (admit, reason) = MempoolEvictionUtility.CheckAdmissionBounds(Reserve("Recover()"));

            Assert.True(admit, reason);
            Assert.True(PoolCount() < Globals.MaxMempoolEntries);
            Assert.True(PoolCount() >= MempoolEvictionUtility.ProtectedPerSender); // the hog's earliest share stays
            for (var i = 0; i < MempoolEvictionUtility.ProtectedPerSender; i++)
            {
                var earliest = $"full{i}";
                Assert.NotNull(TransactionData.GetPool().FindOne(x => x.Hash == earliest));
            }
        }

        [Fact]
        public void OnlyCallBackRecoverWithdrawalVotesAndAttestations_AreDeadlineBound()
        {
            Assert.True(MempoolEvictionUtility.IsDeadlineBound(Reserve("Recover()")));
            Assert.True(MempoolEvictionUtility.IsDeadlineBound(new Transaction { TransactionType = TransactionType.VBTC_V2_WITHDRAWAL_CANCEL }));
            Assert.True(MempoolEvictionUtility.IsDeadlineBound(new Transaction { TransactionType = TransactionType.VBTC_V2_WITHDRAWAL_VOTE }));
            foreach (var attestation in Enum.GetValues<TransactionType>().Where(VerifiedXCore.Bitcoin.Attestation.BtcAttestTx.IsAttestationType))
                Assert.True(MempoolEvictionUtility.IsDeadlineBound(new Transaction { TransactionType = attestation }));
            Assert.False(MempoolEvictionUtility.IsDeadlineBound(Reserve("Register()")));
            Assert.False(MempoolEvictionUtility.IsDeadlineBound(new Transaction { TransactionType = TransactionType.RESERVE, Data = "[\"not an object\"]" }));
            Assert.False(MempoolEvictionUtility.IsDeadlineBound(Send(1M)));
        }

        private static Transaction Bridge(TransactionType type, string from = "xCaster") => new()
        {
            Hash = Guid.NewGuid().ToString("N"), FromAddress = from, ToAddress = from, Amount = 0M, Fee = 0M, Timestamp = 1,
            TransactionType = type, Data = JsonConvert.SerializeObject(new { BaseBurnTxHash = "0x" + new string('a', 64) }),
            TransactionRating = TransactionRating.A,
        };

        /// <summary>
        /// The casters' bridge transactions that carry the committee's votes (fee-free, rated A, the votes aging out within
        /// the hour) are deadline-bound: a pool kept full of same-rated transfers does not hold them out. An exit's completion
        /// or failure carries no votes and does not expire, and a user's bridge lock pays its own fee: neither is.
        /// </summary>
        [Theory]
        [InlineData(TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK)]
        [InlineData(TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC)]
        [InlineData(TransactionType.VBTC_V2_BRIDGE_BURN_REFUND)]
        public void AFullPoolOfSameRatedTransfers_StillAdmitsACastersVotedBridgeTransaction(TransactionType type)
        {
            FillPool(TransactionRating.A);
            foreach (var other in new[] { TransactionType.VBTC_V2_BRIDGE_LOCK, TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC_COMPLETE, TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC_FAIL })
            {
                Assert.False(MempoolEvictionUtility.IsDeadlineBound(Bridge(other)));
                Assert.False(MempoolEvictionUtility.CheckAdmissionBounds(Bridge(other)).admit);
            }

            Assert.True(MempoolEvictionUtility.IsDeadlineBound(Bridge(type)));
            var (admit, reason) = MempoolEvictionUtility.CheckAdmissionBounds(Bridge(type));

            Assert.True(admit, reason);
            Assert.True(PoolCount() < Globals.MaxMempoolEntries);
        }

        /// <summary>
        /// A caster's voted bridge transactions make room in a full pool only within its share: with ProtectedPerSender of
        /// them waiting, another of its own is refused as an ordinary transaction would be. Another caster's is not held.
        /// </summary>
        [Fact]
        public void ACastersVotedBridgeTransactions_MakeRoomOnlyWithinItsShare()
        {
            FillPool(TransactionRating.A);
            var pool = TransactionData.GetPool();
            var share = MempoolEvictionUtility.ProtectedPerSender;
            pool.DeleteMany(x => x.Timestamp < share); // FillPool's first rows make way for the caster's
            pool.InsertBulk(Enumerable.Range(0, MempoolEvictionUtility.ProtectedPerSender).Select(_ => Bridge(TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC)));
            MempoolEvictionUtility.InvalidateAdmissionStats();
            Assert.Equal(Globals.MaxMempoolEntries, PoolCount());

            Assert.False(MempoolEvictionUtility.CheckAdmissionBounds(Bridge(TransactionType.VBTC_V2_BRIDGE_BURN_REFUND)).admit);
            Assert.Equal(Globals.MaxMempoolEntries, PoolCount());

            var (admit, reason) = MempoolEvictionUtility.CheckAdmissionBounds(Bridge(TransactionType.VBTC_V2_BRIDGE_BURN_REFUND, from: "xOtherCaster"));
            Assert.True(admit, reason);
        }

        /// <summary>
        /// One sender has at most MaxPendingVbtcTransfersPerSender vBTC transfers waiting, on every path that inserts: each
        /// check of one of its transfers reads all of them. Other senders, and the sender's other transactions, are not held.
        /// </summary>
        [Fact]
        public async Task ASendersVbtcTransfers_WaitingInThePool_AreBounded()
        {
            // Both hold vBTC on the vault: what its sender does not hold no block takes, and it fills no place.
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
            {
                SmartContractUID = "vault:1", ContractData = VbtcTestContracts.VbtcV2ContractData, MinterAddress = "xVaultOwner", OwnerAddress = "xVaultOwner",
                SCStateTreiTokenizationTXes = new[] { _sender.Address, _receiver.Address }
                    .Select(to => new SmartContractStateTreiTokenizationTX { FromAddress = "+", ToAddress = to, Amount = 1M }).ToList(),
            });
            Transaction VbtcTransfer(string from, int i) => new()
            {
                Hash = $"vbtc-{from}-{i}-{Guid.NewGuid():N}", FromAddress = from, ToAddress = _receiver.Address, Amount = 0M, Fee = 0.0001M,
                Nonce = 0, Timestamp = TimeUtil.GetTime(), TransactionType = TransactionType.VBTC_V2_TRANSFER, TransactionRating = TransactionRating.A,
                Data = JsonConvert.SerializeObject(new { Function = "TransferVBTCV2()", ContractUID = "vault:1", FromAddress = from, ToAddress = _receiver.Address, Amount = 0.00000001M }),
            };
            var pool = TransactionData.GetPool();
            for (var i = 0; i < MempoolEvictionUtility.MaxPendingVbtcTransfersPerSender - 1; i++)
                Assert.True(MempoolEvictionUtility.TryAdmitAndInsert(VbtcTransfer(_sender.Address, i), pool, out var why), why);
            var last = VbtcTransfer(_sender.Address, 999);
            Assert.True(MempoolEvictionUtility.TryAdmitAndInsert(last, pool, out var lastWhy), lastWhy); // the last place

            var over = VbtcTransfer(_sender.Address, 1000);
            Assert.False(MempoolEvictionUtility.TryAdmitAndInsert(over, pool, out var refused));
            Assert.Contains($"already has {MempoolEvictionUtility.MaxPendingVbtcTransfersPerSender} vBTC transfers waiting", refused);
            Assert.False(await TransactionData.AddToPool(over));   // this node's own route too
            Assert.Null(pool.FindOne(x => x.Hash == over.Hash));

            Assert.True(MempoolEvictionUtility.TryAdmitAndInsert(VbtcTransfer(_receiver.Address, 0), pool, out var otherWhy), otherWhy);
            var plain = Send(1M);
            plain.TransactionRating = TransactionRating.A;
            Assert.True(MempoolEvictionUtility.TryAdmitAndInsert(plain, pool, out var plainWhy), plainWhy);

            // Once one is mined (out of the pool), the sender has a place again.
            pool.DeleteManySafe(x => x.Hash == last.Hash);
            Assert.True(MempoolEvictionUtility.TryAdmitAndInsert(over, pool, out var againWhy), againWhy);
        }

        [Fact]
        public async Task ATransactionJustUnderTheCapAtAdmission_ButOverItInABlock_IsRefusedAtAdmission()
        {
            // Pad the Data until the transaction, as admission sees it (no Height, no stored Id), is just under the cap.
            var tx = Send(1M, data: JsonConvert.SerializeObject(new[] { "" }));
            var padding = LedgerIntegrityRules.DefaultMaxTxSizeBytes - JsonConvert.SerializeObject(tx).Length - 30;
            tx = Send(1M, data: JsonConvert.SerializeObject(new[] { new string('p', padding) }));
            Assert.True(TransactionValidatorService.VerifyTXSize(tx, LedgerIntegrityRules.DefaultMaxTxSizeBytes)); // fits as admitted
            Assert.False(TransactionValidatorService.VerifyTXSize(TransactionValidatorService.AsCarriedInABlock(tx), LedgerIntegrityRules.DefaultMaxTxSizeBytes)); // not in a block

            var (_, why) = await TransactionValidatorService.VerifyTX(tx);
            Assert.Contains("too large", why);
        }

        [Fact]
        public async Task AnOrdinaryTransaction_IsNotRefusedForSize()
        {
            var (_, why) = await TransactionValidatorService.VerifyTX(Send(1M));
            Assert.DoesNotContain("too large", why ?? "");
        }

        [Fact]
        public void AnInsertThatFails_EvictsNothing()
        {
            var tx = Send(1M);
            tx.TransactionRating = TransactionRating.A;     // outranks every pooled entry, so room would be made for it

            // A pooled row with another hash but this transaction's signature, under a unique index: the insert fails.
            var pool = TransactionData.GetPool();
            pool.InsertBulk(Enumerable.Range(0, Globals.MaxMempoolEntries).Select(i => new Transaction
            {
                Hash = $"d{i}", FromAddress = "x", ToAddress = "y", Amount = 1M, Fee = 1M, Timestamp = i,
                TransactionType = TransactionType.TX, TransactionRating = TransactionRating.D,
                Signature = i == 0 ? tx.Signature : $"s{i}",
            }));
            pool.EnsureIndex(x => x.Signature, unique: true);
            MempoolEvictionUtility.InvalidateAdmissionStats();

            Assert.False(MempoolEvictionUtility.TryAdmitAndInsert(tx, pool, out var reason));
            Assert.Contains("insert failed", reason);
            Assert.Equal(Globals.MaxMempoolEntries, PoolCount());

            pool.DropIndex("Signature");                    // the same transaction, once the insert can succeed, makes room
            Assert.True(MempoolEvictionUtility.TryAdmitAndInsert(tx, pool, out var e2), e2);
            Assert.True(PoolCount() < Globals.MaxMempoolEntries);
            Assert.NotNull(pool.FindOne(x => x.Hash == tx.Hash));
        }
    }
}
