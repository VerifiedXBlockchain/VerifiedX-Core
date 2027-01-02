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
    public partial class MempoolAdmissionBoundsTests : IDisposable
    {
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath;
        private readonly Block _priorLastBlock;
                private readonly (PrivateKey Key, string Pub, string Address) _sender = NewKey();
        private readonly (PrivateKey Key, string Pub, string Address) _receiver = NewKey();

        /// <summary>A peer takes what this node sends: what it relays is not what these tests check.</summary>
        private readonly PeersTakeEverySend _peers = new();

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
            _peers.Dispose();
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

        [Fact]
        public void CheckAdmissionBounds_RefusesAFeeBelowTheFloor_AndAdmitsANormalFee()
        {
            Assert.False(MempoolEvictionUtility.CheckAdmissionBounds(UnderFloor()).admit);
            Assert.True(MempoolEvictionUtility.CheckAdmissionBounds(Send(1M)).admit);
        }

        private static void Pool(string hash, TransactionRating rating, long timestamp, string from = "x") =>
            TransactionData.GetPool().Insert(new Transaction { Hash = hash, FromAddress = from, ToAddress = "y", Amount = 1M, Fee = 1M, Timestamp = timestamp, TransactionType = TransactionType.TX, TransactionRating = rating });

        private static string[] Pooled() => TransactionData.GetPool().FindAll().Select(x => x.Hash).OrderBy(x => x).ToArray();

        /// <summary>A payment that finds the pool full takes the place of one rated below it, the latest to arrive, and of none rated as well.</summary>
        [Fact]
        public void EvictingForAnIncomingTx_RemovesOnlyEntriesRatedBelowIt()
        {
            FillPool(TransactionRating.B);
            var pool = TransactionData.GetPool();
            foreach (var hash in new[] { "full0", "full1" }) Assert.Equal(1, pool.DeleteManySafe(x => x.Hash == hash));
            Pool("c-old", TransactionRating.C, 1, from: "xOld");
            Pool("c-new", TransactionRating.C, 2, from: "xNew");
            MempoolEvictionUtility.RecordArrivalForTests("c-old", DateTime.UtcNow.AddMinutes(-5));
            MempoolEvictionUtility.RecordArrivalForTests("c-new", DateTime.UtcNow);
            MempoolEvictionUtility.InvalidateAdmissionStats();
            var tx = Send(1M, TransactionRating.C);
            Assert.False(MempoolEvictionUtility.CheckAdmissionBounds(tx).admit);
            Assert.Equal(Globals.MaxMempoolEntries, PoolCount());

            tx.TransactionRating = TransactionRating.B;
            Assert.True(MempoolEvictionUtility.CheckAdmissionBounds(tx).admit);
            Assert.Equal(Globals.MaxMempoolEntries - 2, pool.Count(x => x.TransactionRating == TransactionRating.B));
            Assert.Equal(new[] { "c-old" }, pool.Find(x => x.TransactionRating == TransactionRating.C).Select(x => x.Hash));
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

        /// <summary>
        /// Those with no arrival noted, this node's own and those a restart found in the pool, go by the order they were put in it, also where
        /// kinds with as much waiting are compared.
        /// </summary>
        [Fact]
        public void OfKindsWithAsMuchWaiting_TheLatestPutInThePoolIsEvictedFirst_AlsoWithNoArrivalNoted()
        {
            foreach (var type in new[] { TransactionType.NFT_TX, TransactionType.SC_TX, TransactionType.FTKN_TX, TransactionType.ADNR })
                TransactionData.GetPool().Insert(new Transaction { Hash = type.ToString(), FromAddress = "x", ToAddress = "y", Amount = 0M, Fee = 1M, Timestamp = 1, TransactionType = type, TransactionRating = TransactionRating.C });

            Assert.Equal(new[] { "ADNR", "FTKN_TX", "SC_TX" }, MempoolEvictionUtility.EvictLowestPriority(targetCount: 1));
            Assert.Equal(new[] { "NFT_TX" }, Pooled());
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

        /// <summary>A payment submitted raw gets into a pool that contract calls have filled, and the pool's cleanup takes the calls, not the payment.</summary>
        [Theory]
        [InlineData(0.05)]
        [InlineData(0.0005)]
        public async Task ARawPayment_GetsIntoAPoolFullOfContractCalls_AndTheCleanupLeavesIt(double amount)
        {
            FillPool(TransactionRating.A, TransactionType.SC_TX, "{}");
            var tx = Send((decimal)amount);
            var result = await Submit(tx);
            Assert.True((string?)result["Result"] == "Success", result.ToString(Formatting.None));

            // Past its limit, as a pool a node had before it restarted can be.
            var pool = TransactionData.GetPool();
            pool.InsertBulk(Enumerable.Range(0, 1_000).Select(i => new Transaction
            {
                Hash = $"more{i}", FromAddress = $"xMore{i}", ToAddress = "y", Amount = 1M, Fee = 1M, Timestamp = TimeUtil.GetTime(),
                TransactionType = TransactionType.SC_TX, Data = "{}", TransactionRating = TransactionRating.A,
            }));
            Assert.Equal(9_000, pool.Count() - MempoolEvictionUtility.EvictLowestPriority(targetCount: 9_000).Count);
            Assert.NotNull(pool.FindOne(x => x.Hash == tx.Hash));
        }

        [Fact]
        public void EvictionThatCannotMakeRoom_EvictsNothing()
        {
            Pool("c-old", TransactionRating.C, 1);
            Pool("c-new", TransactionRating.C, 2);
            MempoolEvictionUtility.InvalidateAdmissionStats();
            var tooLarge = Send(1M, TransactionRating.A);
            tooLarge.Fee = 1_000M;
            tooLarge.Signature = new string('s', (int)Globals.MaxMempoolSizeBytes);

            Assert.False(MempoolEvictionUtility.CheckAdmissionBounds(tooLarge).admit);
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
            var reads = MempoolEvictionUtility.WholePoolReadsForTests;
            foreach (var other in new[] { TransactionRating.C, TransactionRating.D, TransactionRating.B, TransactionRating.A })
            {
                tx.TransactionRating = other;
                Assert.Equal(other == TransactionRating.A, MempoolEvictionUtility.CheckAdmissionBounds(tx).admit); // rated as well, it goes before the many of one sender
            }
            Assert.Equal(reads, MempoolEvictionUtility.WholePoolReadsForTests);
        }

        /// <summary>
        /// Arrivals that each make room for themselves by taking out one that is a little larger, with small ones between them that find
        /// room, cost one read of the pool, not one each; and the rows kept of it stay the pool's own.
        /// </summary>
        [Fact]
        public void ArrivalsThatEachTakeOnePlaceOfAFullPool_CostOneReadOfIt()
        {
            var pool = TransactionData.GetPool();
            var ttl = MempoolEvictionUtility.AdmissionSizeCacheTtl;
            MempoolEvictionUtility.AdmissionSizeCacheTtl = TimeSpan.FromHours(1);
            var random = new Random(7);
            Transaction Call(int chars, string from) => new()
            {
                Hash = Guid.NewGuid().ToString("N"), FromAddress = from, ToAddress = "y", Amount = 0M, Fee = 1M, Timestamp = 1, Signature = "s",
                TransactionType = TransactionType.SC_TX, TransactionRating = TransactionRating.A, Data = new string('d', chars),
            };
            try
            {
                pool.InsertBulk(Enumerable.Range(0, 1_780).Select(i => Call(29_000 + i % 100, $"x{i}")));
                MempoolEvictionUtility.InvalidateAdmissionStats();
                Assert.InRange(Globals.MaxMempoolSizeBytes - MempoolEvictionUtility.GetAdmissionStats().sizeBytes, 0, 1_000_000);
                var reads = MempoolEvictionUtility.WholePoolReadsForTests;
                var (entered, left) = (0, 0);
                for (var i = 0; i < 300; i++)
                {
                    var before = pool.Count();
                    if (!MempoolEvictionUtility.TryAdmitAndInsert(Call(i % 5 == 0 ? 10 : 29_095 - random.Next(95), $"xNew{i}"), pool)) continue;
                    entered++;
                    left += before + 1 - pool.Count();
                }
                Assert.True(entered > 200 && left > 100, $"{entered} entered, {left} made room");
                Assert.Equal(reads + 1, MempoolEvictionUtility.WholePoolReadsForTests);

                // What goes next is the same as when the pool is read again.
                string[] Next() => MempoolEvictionUtility.ChosenForTests(Call(29_000, "xLast")) ?? Array.Empty<string>();
                while (Next().Length == 0) Assert.True(MempoolEvictionUtility.TryAdmitAndInsert(Call(29_099, $"xFill{pool.Count()}"), pool)); // up to where it is full
                var kept = Next();
                Assert.Equal(reads + 1, MempoolEvictionUtility.WholePoolReadsForTests);
                MempoolEvictionUtility.InvalidateAdmissionStats();
                Assert.NotEmpty(kept);
                Assert.Equal(Next(), kept);
                Assert.Equal(reads + 2, MempoolEvictionUtility.WholePoolReadsForTests);
            }
            finally
            {
                MempoolEvictionUtility.AdmissionSizeCacheTtl = ttl;
                MempoolEvictionUtility.InvalidateAdmissionStats();
            }
        }

        /// <summary>
        /// Payments of this node's own go into a full pool without a time of arrival. When they are the most of one sender the latest makes
        /// room first, so no nonce is missing before those that stay.
        /// </summary>
        [Fact]
        public async Task OfThisNodesOwnPayments_TheLatestMakesRoomFirst_AlsoWithoutReadingThePoolAgain()
        {
            FillPool(TransactionRating.A, sender: i => i < 4 ? "xFour" : $"x{i}");
            var pool = TransactionData.GetPool();
            var ttl = MempoolEvictionUtility.AdmissionSizeCacheTtl;
            MempoolEvictionUtility.AdmissionSizeCacheTtl = TimeSpan.FromHours(1);
            try
            {
                string[] OwnChosen() => MempoolEvictionUtility.ChosenForTests(Payment("next", "xNew"))!.Where(x => x.StartsWith("own")).ToArray();
                Transaction Payment(string hash, string from) => new() { Hash = hash, FromAddress = from, ToAddress = "y", Amount = 1M, Fee = 1M, Timestamp = 1, TransactionType = TransactionType.TX, TransactionRating = TransactionRating.A };
                var reads = MempoolEvictionUtility.WholePoolReadsForTests;
                Assert.True(MempoolEvictionUtility.TryAdmitAndInsert(Payment("first", "xFirst"), pool));
                for (var nonce = 0; nonce < 6; nonce++) Assert.True(await TransactionData.AddToPool(Payment($"own{nonce}", "xWallet")));
                Assert.Equal(new[] { "own5", "own4", "own3", "own2", "own1" }, OwnChosen()); // the pool has six too many
                Assert.Equal(reads + 1, MempoolEvictionUtility.WholePoolReadsForTests);
                MempoolEvictionUtility.InvalidateAdmissionStats();
                Assert.Equal(new[] { "own5", "own4", "own3", "own2", "own1" }, OwnChosen());
            }
            finally
            {
                MempoolEvictionUtility.AdmissionSizeCacheTtl = ttl;
                MempoolEvictionUtility.InvalidateAdmissionStats();
            }
        }

        /// <summary>
        /// A payment of this node's own is in the pool's byte total as soon as it waits, and out of it once another takes its place, or it leaves: not
        /// from the next recount on, before which it was taken off without having been counted. The pool is not read again for it.
        /// </summary>
        [Fact]
        public async Task ThisNodesOwnPayment_IsInTheByteTotalFromTheStart_AndLeavesItAsItWas()
        {
            FillPool(TransactionRating.A);
            var pool = TransactionData.GetPool();
            var ttl = MempoolEvictionUtility.AdmissionSizeCacheTtl;
            MempoolEvictionUtility.AdmissionSizeCacheTtl = TimeSpan.FromHours(1);
            try
            {
                Transaction Payment(string hash, TransactionRating rating, int bytes) => new() { Hash = hash, FromAddress = "x" + hash, ToAddress = "y", Amount = 1M, Fee = 1M, Timestamp = 1, TransactionType = TransactionType.TX, TransactionRating = rating, Data = new string('d', bytes) };
                void IsExact() => Assert.Equal(MempoolEvictionUtility.GetMempoolStats(), MempoolEvictionUtility.GetAdmissionStats());
                Assert.Equal(3, pool.DeleteManySafe(x => x.Hash == "full0" || x.Hash == "full1" || x.Hash == "full2"));
                MempoolEvictionUtility.InvalidateAdmissionStats();
                IsExact();
                Assert.True(await TransactionData.AddToPool(Payment("own", TransactionRating.F, 20_000)));
                IsExact();
                foreach (var (hash, rating) in new[] { ("low", TransactionRating.D), ("fills", TransactionRating.A) }) Assert.True(MempoolEvictionUtility.TryAdmitAndInsert(Payment(hash, rating, 10), pool));
                Assert.Equal(new[] { "own" }, MempoolEvictionUtility.ChosenForTests(Payment("next", TransactionRating.A, 10)));
                var reads = MempoolEvictionUtility.WholePoolReadsForTests;
                Assert.True(MempoolEvictionUtility.TryAdmitAndInsert(Payment("evicts", TransactionRating.A, 10), pool));
                Assert.False(pool.Exists(x => x.Hash == "own"));
                IsExact();

                // Into a pool that is kept and has no room, and out of it for the one after it, which needs two places.
                Assert.True(await TransactionData.AddToPool(Payment("own2", TransactionRating.F, 20_000)));
                IsExact();
                Assert.True(MempoolEvictionUtility.TryAdmitAndInsert(Payment("evicts2", TransactionRating.A, 10), pool));
                Assert.False(pool.Exists(x => x.Hash == "own2" || x.Hash == "low"));
                IsExact();
                Assert.Equal(reads, MempoolEvictionUtility.WholePoolReadsForTests);

                // And as a block takes it.
                var own = Payment("own3", TransactionRating.A, 5_000);
                Assert.True(await TransactionData.AddToPool(own));
                Assert.Equal(1, pool.DeleteManySafe(x => x.Hash == "own3"));
                MempoolEvictionUtility.NoteRemoved(own);
                IsExact();
            }
            finally
            {
                MempoolEvictionUtility.AdmissionSizeCacheTtl = ttl;
                MempoolEvictionUtility.InvalidateAdmissionStats();
            }
        }

        /// <summary>
        /// Payments that read a contract wait among the contract calls, where a block takes them from too: however many there are, an ordinary
        /// payment finds the payments' part of the pool. Those the pool kept over a restart do once their text was read.
        /// </summary>
        [Fact]
        public void PaymentsThatReadAContract_TakeNoRoomOfOrdinaryPayments()
        {
            Transaction Payment(string hash, string? data = null) => new() { Hash = hash, FromAddress = "x" + hash, ToAddress = "y", Amount = 1M, Fee = 1M, Timestamp = 1, TransactionType = TransactionType.TX, TransactionRating = TransactionRating.A, Data = data };
            const string reads = "{\"Function\":\"Transfer()\",\"ContractUID\":\"abc:1\"}";
            FillPool(TransactionRating.A, data: reads);
            var pool = TransactionData.GetPool();
            Assert.Null(MempoolEvictionUtility.ChosenForTests(Payment("early"))); // no text was read yet: the oldest of equals stay
            Assert.Empty(CandidateFacts.ReadMissing(pool.FindAll().ToList(), long.MaxValue, () => 0));
            MempoolEvictionUtility.InvalidateAdmissionStats();

            var half = Globals.MaxMempoolEntries / 2;
            Assert.True(MempoolEvictionUtility.TryAdmitAndInsert(Payment("plain"), pool, out var reason), reason);
            Assert.Equal(1, pool.Count(x => x.Data == null));
            Assert.Equal(Globals.MaxMempoolEntries, PoolCount());

            // Beside as many ordinary ones as their part holds, one that reads takes the place of a contract call and not of one of those.
            pool.DeleteAll();
            pool.InsertBulk(Enumerable.Range(0, half).Select(i => Payment($"plain{i}")));
            pool.InsertBulk(Enumerable.Range(0, Globals.MaxMempoolEntries - half).Select(i => new Transaction { Hash = $"call{i}", FromAddress = $"xc{i}", ToAddress = "y", Fee = 1M, Timestamp = 1, TransactionType = TransactionType.SC_TX, TransactionRating = TransactionRating.A, Data = "{}" }));
            MempoolEvictionUtility.InvalidateAdmissionStats();
            Assert.Equal(half, MempoolSizeUtility.PartOf(Globals.MaxMempoolEntries, MempoolSizeUtility.Lane.Payments));
            Assert.True(MempoolEvictionUtility.TryAdmitAndInsert(Payment("reads", reads), pool, out reason), reason);
            Assert.Equal((half, Globals.MaxMempoolEntries - half - 1), (pool.Count(x => x.Data == null), pool.Count(x => x.TransactionType == TransactionType.SC_TX)));
        }

        /// <summary>
        /// All that make room for one arrival leave in one write of the store, however many they are: every other arrival waits for it, and
        /// one write for each took most of that time. What they had leaves the byte total with them.
        /// </summary>
        [Fact]
        public void ManyThatMakeRoomForOneArrival_LeaveInOneWrite()
        {
            Transaction Call(string hash, int bytes, TransactionRating rating) => new() { Hash = hash, FromAddress = "x" + hash, ToAddress = "y", Fee = 100M, Timestamp = 1, TransactionType = TransactionType.SC_TX, TransactionRating = rating, Data = new string('d', bytes) };
            var pool = TransactionData.GetPool();
            pool.InsertBulk(Enumerable.Range(0, 4_990).Select(i => Call($"c{i}", 10_300, i < 200 ? TransactionRating.D : TransactionRating.A)));
            MempoolEvictionUtility.InvalidateAdmissionStats();
            var ttl = MempoolEvictionUtility.AdmissionSizeCacheTtl;
            MempoolEvictionUtility.AdmissionSizeCacheTtl = TimeSpan.FromHours(1);
            var store = DbContext.DB_Mempool;
            var checkpoints = store.CheckpointSize;
            store.CheckpointSize = 0; // one would start the count of its writes again
            try
            {
                int Writes() => store.GetCollection("$database").FindAll().Single()["currentReadVersion"].AsInt32;
                var large = Call("large", 700_000, TransactionRating.A);
                var chosen = MempoolEvictionUtility.ChosenForTests(large)!;
                Assert.InRange(chosen.Length, 50, 200);
                var before = Writes();
                Assert.True(MempoolEvictionUtility.TryAdmitAndInsert(large, pool, out var reason), reason);
                Assert.Equal(2, Writes() - before); // its own insert, and one for all of them
                Assert.Equal(4_990 + 1 - chosen.Length, pool.Count());
                Assert.DoesNotContain(pool.FindAll(), x => chosen.Contains(x.Hash));
                Assert.Equal(MempoolEvictionUtility.GetMempoolStats(), MempoolEvictionUtility.GetAdmissionStats());
            }
            finally
            {
                store.CheckpointSize = checkpoints;
                MempoolEvictionUtility.AdmissionSizeCacheTtl = ttl;
                MempoolEvictionUtility.InvalidateAdmissionStats();
            }
        }

        /// <summary>
        /// What leaves the pool while a recount reads it is not in the new total, also of a pool kept over a restart, none of whose rows
        /// has been measured yet.
        /// </summary>
        [Fact]
        public void WhatLeavesDuringARecount_IsNotInItsTotal_AlsoTheFirstAfterARestart()
        {
            var ttl = MempoolEvictionUtility.AdmissionSizeCacheTtl;
            MempoolEvictionUtility.AdmissionSizeCacheTtl = TimeSpan.FromHours(1);
            var pool = TransactionData.GetPool();
            var hashes = Enumerable.Range(0, 3).Select(i => $"kept{i}-{Guid.NewGuid():N}").ToArray(); // measured by no other test
            try
            {
                foreach (var hash in hashes) Pool(hash, TransactionRating.A, 1);
                MempoolEvictionUtility.InvalidateAdmissionStats();
                MempoolEvictionUtility.RecountReadForTests = () =>
                {
                    Assert.Equal(1, pool.DeleteManySafe(DbQuery.EQ("Hash", hashes[1])));
                    TransactionData.ReleasePrivateMempoolNullifiersForTx(hashes[1]); // as a block does
                };
                Assert.Equal(MempoolEvictionUtility.CalculateTransactionSize(pool.FindAll().First()) * 2, MempoolEvictionUtility.GetAdmissionStats().sizeBytes);
                Assert.Equal(MempoolEvictionUtility.GetMempoolStats(), MempoolEvictionUtility.GetAdmissionStats());
            }
            finally
            {
                MempoolEvictionUtility.RecountReadForTests = null;
                MempoolEvictionUtility.AdmissionSizeCacheTtl = ttl;
                MempoolEvictionUtility.InvalidateAdmissionStats();
            }
        }

        /// <summary>A full pool makes room from its own rows: that the vBTC store can not be read keeps no payment out.</summary>
        [Fact]
        public void AFullPool_MakesRoomForAPayment_WhileTheVbtcStoreCanNotBeRead()
        {
            FillPool(TransactionRating.A, TransactionType.SC_TX, "{}");
            DbContext.DB_vBTC.Dispose();
            Assert.True(MempoolEvictionUtility.TryAdmitAndInsert(Send(1M, TransactionRating.A), TransactionData.GetPool(), out var reason), reason);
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
                Hash = $"full{i}", FromAddress = sender?.Invoke(i) ?? $"x{i}", ToAddress = "y", Amount = 1M, Fee = 1M, Timestamp = i,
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

        private static Transaction Reserve(string function, string of = "pending") => new Transaction
        {
            Hash = Guid.NewGuid().ToString("N"), FromAddress = "xRBXowner", ToAddress = "xRBXowner", Amount = 0M, Fee = 1M, Timestamp = 1,
            TransactionType = TransactionType.RESERVE, Data = JsonConvert.SerializeObject(new { Function = function, Hash = of }),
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
            Assert.False(MempoolEvictionUtility.CheckAdmissionBounds(transfer).admit); // as many as payments may take wait, each of another sender

            var (admit, reason) = MempoolEvictionUtility.CheckAdmissionBounds(Reserve(function));

            Assert.True(admit, reason); // neither the same rating nor the refusal a moment ago holds it out
            Assert.True(PoolCount() < Globals.MaxMempoolEntries);
        }

        [Fact]
        public void ACallBack_DoesNotDisplaceOtherSendersOnlyOnes_ARecoverTakesTheLatestOfThem()
        {
            FillPool(TransactionRating.A, TransactionType.RESERVE, JsonConvert.SerializeObject(new { Function = "CallBack()", Hash = "other" }), i => $"owner{i}");

            Assert.False(MempoolEvictionUtility.CheckAdmissionBounds(Reserve("CallBack()")).admit);
            Assert.Equal(Globals.MaxMempoolEntries, PoolCount());
            Assert.True(MempoolEvictionUtility.CheckAdmissionBounds(Reserve("Recover()")).admit);
            Assert.Equal(Globals.MaxMempoolEntries - 1, PoolCount());
        }

        /// <summary>
        /// A transaction that a full pool has no room for is refused again without the pool being read again, also when several kinds
        /// of them are sent in turn. One that finds room is admitted of the same read; once others have come into the pool it is read again.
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
                Transaction CallBack(TransactionRating rating, int more = 0, string of = "pending")
                {
                    var tx = Reserve("CallBack()", of);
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
                var (large, small) = (CallBack(TransactionRating.B, 500, "another"), CallBack(TransactionRating.C, of: "a third"));

                Assert.Equal(1, ReadsFor(large, admitted: false));
                for (var less = 499; less > 0; less -= 100)
                    Assert.Equal(0, ReadsFor(CallBack(TransactionRating.B, less), admitted: false));
                for (var again = 0; again < 3; again++)
                    Assert.Equal(0, ReadsFor(large, admitted: false) + ReadsFor(small, admitted: false));
                Assert.Equal(0, ReadsFor(CallBack(TransactionRating.D), admitted: false));
                Assert.Equal(Globals.MaxMempoolEntries, PoolCount());

                Assert.Equal(0, ReadsFor(CallBack(TransactionRating.A), admitted: true));

                // It took one place and left the pool full: still nothing for those, and a payment gets in, its part being empty.
                Assert.Equal(Globals.MaxMempoolEntries, PoolCount());
                Assert.Equal(0, ReadsFor(large, admitted: false) + ReadsFor(small, admitted: false) + ReadsFor(Send(1M, TransactionRating.D), admitted: true));
                Assert.Equal(Globals.MaxMempoolEntries, PoolCount());

                // This node's own go in whatever the limit is, and cost the next arrival no read either.
                var own = CallBack(TransactionRating.A, of: "own");
                Assert.True(TransactionData.AddToPool(own).GetAwaiter().GetResult());
                Assert.Equal(0, ReadsFor(large, admitted: false));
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
            Transaction Waiting(string from, int bytes, TransactionRating rating = TransactionRating.A) => new()
            {
                Id = LiteDB.ObjectId.NewObjectId(), Hash = $"waits-{from}", FromAddress = from, ToAddress = "y", Amount = 1M, Fee = 1M, Timestamp = 1, TransactionType = TransactionType.RESERVE, TransactionRating = rating,
                Data = JsonConvert.SerializeObject(new { Function = "CallBack()", Hash = "other", Pad = new string('p', bytes) }),
            };
            var filled = Enumerable.Range(0, 52).Select(i => Waiting($"owner{i}", 1_000_000)).Append(Waiting("leaves", 3_000)).Append(Waiting("goes", 2_000, TransactionRating.D)).ToList();
            var last = Waiting("last", 0);
            filled.Add(Waiting("last", (int)(Globals.MaxMempoolSizeBytes - filled.Append(last).Sum(MempoolEvictionUtility.CalculateTransactionSize))));
            pool.InsertBulk(filled);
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
                if (!oneLeaves) Assert.Equal(0, ReadsFor(100, admitted: true));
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
        public void OneSendersManyCallbacks_MakeRoomForAnotherOwners_TheLatestFirst()
        {
            FillPool(TransactionRating.A, TransactionType.RESERVE, JsonConvert.SerializeObject(new { Function = "CallBack()", Hash = "other" }), _ => "xRBXhog");

            var (admit, reason) = MempoolEvictionUtility.CheckAdmissionBounds(Reserve("Recover()"));

            Assert.True(admit, reason);
            Assert.True(PoolCount() < Globals.MaxMempoolEntries);
            Assert.Equal(Enumerable.Range(0, Globals.MaxMempoolEntries - 1).Select(i => $"full{i}").OrderBy(x => x), Pooled().OrderBy(x => x)); // its earliest stay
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
        /// The casters' bridge transactions (fee-free, rated A) have the priority kinds' part of the pool, whether they carry the
        /// committee's votes, which age out within the hour, or complete or fail an exit: a pool kept full of same-rated transfers does
        /// not hold them out. A user's bridge lock waits with the contract calls, which have a part of their own.
        /// </summary>
        [Theory]
        [InlineData(TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK, true)]
        [InlineData(TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC, true)]
        [InlineData(TransactionType.VBTC_V2_BRIDGE_BURN_REFUND, true)]
        [InlineData(TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC_COMPLETE, false)]
        [InlineData(TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC_FAIL, false)]
        [InlineData(TransactionType.VBTC_V2_BRIDGE_LOCK, false)]
        public void AFullPoolOfSameRatedTransfers_StillAdmitsABridgeTransaction(TransactionType type, bool deadline)
        {
            FillPool(TransactionRating.A);

            Assert.Equal(deadline, MempoolEvictionUtility.IsDeadlineBound(Bridge(type)));
            var bridge = Bridge(type);
            if (type == TransactionType.VBTC_V2_BRIDGE_LOCK) bridge.Fee = 1M; // a user pays for its own
            var (admit, reason) = MempoolEvictionUtility.CheckAdmissionBounds(bridge);

            Assert.True(admit, reason);
            Assert.True(PoolCount() < Globals.MaxMempoolEntries);
        }

        /// <summary>
        /// A caster has as many exits waiting as the priority kinds' part has room for. Once that part is full, its next takes nobody's
        /// place who has fewer, and another caster's first takes the place of its latest.
        /// </summary>
        [Fact]
        public void ACastersManyBridgeTransactions_TakeNoRoomFromThoseWithFewer_WhenTheirPartIsFull()
        {
            var full = (int)MempoolSizeUtility.PartOf(Globals.MaxMempoolEntries, MempoolSizeUtility.Lane.Priority);
            var pool = TransactionData.GetPool();
            pool.InsertBulk(Enumerable.Range(0, Globals.MaxMempoolEntries).Select(i => new Transaction
            {
                Hash = $"full{i}", FromAddress = i < 20 ? "xCaster" : $"x{i}", ToAddress = "y", Amount = 1M, Fee = i < full ? 0M : 1M, Timestamp = i, TransactionRating = TransactionRating.A,
                TransactionType = i < full ? TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC : i < 3 * full ? TransactionType.TX : TransactionType.FTKN_TX,
            }));
            MempoolEvictionUtility.InvalidateAdmissionStats();

            Assert.False(MempoolEvictionUtility.CheckAdmissionBounds(Bridge(TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC)).admit);
            Assert.Equal(Globals.MaxMempoolEntries, PoolCount());

            var (admit, reason) = MempoolEvictionUtility.CheckAdmissionBounds(Bridge(TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC, from: "xOtherCaster"));
            Assert.True(admit, reason);
            Assert.Equal(Enumerable.Range(0, 19).Select(i => $"full{i}"), pool.Find(x => x.FromAddress == "xCaster").Select(x => x.Hash).OrderBy(x => x.Length).ThenBy(x => x)); // its latest went
            Assert.Equal(Globals.MaxMempoolEntries - 1, PoolCount());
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
            Assert.Equal(Globals.MaxMempoolEntries, PoolCount());
            Assert.NotNull(pool.FindOne(x => x.Hash == tx.Hash));
        }
    }
}
