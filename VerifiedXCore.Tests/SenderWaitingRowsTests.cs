using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The checks of a sender's waiting transactions (the overspend check every ingress and the block builder run, the
    /// per-sender limits at admission, the rating) count, sum or pick that sender's rows by kind. Some kinds have no
    /// per-sender limit, and each row can carry tens of kilobytes of data, so reading every row whole made each check of
    /// that sender's next transaction cost what all its waiting rows carry. The rows are now read without their Data, and
    /// a row is read whole only where a check reads its Data. The verdicts are the same.
    /// </summary>
    [Collection("DbContextSequential")]
    public class SenderWaitingRowsTests : IDisposable
    {
        private const long Height = 5_000;
        private static readonly VerifiedXCore.EllipticCurve.PrivateKey SenderKey = new("secp256k1");
        private static readonly string SenderPub = "04" + Convert.ToHexString(SenderKey.publicKey().toString()).ToLowerInvariant();
        private static readonly string Sender = AccountData.GetHumanAddress(SenderPub);
        private const int DataChars = 20_000;
        /// <summary>The fee every waiting row of the fills pays: requests, cancels, creations and shields all pay one, above
        /// the pool's floor for their size.</summary>
        private const decimal Fee = 0.0001M;

        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly Block _priorLastBlock = Globals.LastBlock;

        public SenderWaitingRowsTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"waitingrows_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
            Globals.LastBlock = new Block { Height = Height };
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = Sender, Balance = 10M, Nonce = 0 });
        }

        public void Dispose()
        {
            try { DbContext.CloseDB(); } catch { }
            Globals.LastBlock = _priorLastBlock;
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private static LiteDB.ILiteCollection<Transaction> Pool => TransactionData.GetPool();

        private static string Padded(int chars) => JsonConvert.SerializeObject(new { Function = "Padding()", Note = new string('p', chars) });

        private static Transaction Row(TransactionType type, int nonce, string? data = null, decimal amount = 0M, decimal fee = 0M, string? from = null) => new()
        {
            Hash = $"{type}-{nonce}-{Guid.NewGuid():N}", FromAddress = from ?? Sender, ToAddress = from ?? Sender, Amount = amount, Fee = fee, Nonce = nonce,
            Timestamp = 1_700_000_000 + nonce, TransactionType = type, Data = data ?? Padded(DataChars), Signature = "sig-" + nonce,
            TransactionRating = TransactionRating.A,
        };

        /// <summary>
        /// The sender's waiting rows replaced by <paramref name="each"/> of every kind no per-sender limit holds, each
        /// carrying <paramref name="chars"/> characters of data and paying a fee, as each of these kinds must.
        /// </summary>
        private static void FillWithUnlimitedKinds(int each, int chars, bool withShields = true)
        {
            Pool.DeleteAll();
            var nonce = 0;
            var kinds = new List<TransactionType> { TransactionType.VBTC_V2_WITHDRAWAL_REQUEST, TransactionType.VBTC_V2_WITHDRAWAL_CANCEL, TransactionType.VBTC_V2_CONTRACT_CREATE };
            if (withShields) kinds.Add(TransactionType.VFX_SHIELD);
            foreach (var kind in kinds)
                for (var i = 0; i < each; i++)
                {
                    // Seed the full historical pool, including rows above the current admission allowance.
                    var row = Row(kind, nonce++, Padded(chars), amount: kind == TransactionType.VFX_SHIELD ? 0.01M : 0M, fee: Fee);
                    row.Build();
                    row.Signature = SignatureService.CreateSignature(row.Hash, SenderKey, SenderPub);
                    Assert.NotNull(Pool.InsertSafe(row));
                    MempoolEvictionUtility.NoteInserted(row);
                }
        }

        /// <summary>What <paramref name="work"/> allocates on this thread, measured on its second run (the first warms the store's cache).</summary>
        private static long Allocated(Action work)
        {
            work();
            var before = GC.GetAllocatedBytesForCurrentThread();
            work();
            return GC.GetAllocatedBytesForCurrentThread() - before;
        }

        /// <summary>
        /// What <paramref name="work"/> costs more when <paramref name="fill"/> gives the sender's waiting rows large data
        /// instead of small, against what reading those rows whole costs more: at most a tenth of it.
        /// </summary>
        private static void DoesNotGrowWithTheData(string check, Action<int> fill, Action work)
        {
            fill(100);
            var smallWhole = Allocated(() => Pool.Find(x => x.FromAddress == Sender).ToList());
            var small = Allocated(work);
            fill(DataChars);
            var largeWhole = Allocated(() => Pool.Find(x => x.FromAddress == Sender).ToList());
            var large = Allocated(work);
            var wholeGrowth = largeWhole - smallWhole;
            Assert.True(wholeGrowth > Pool.Count() * (long)DataChars, $"reading the rows whole grew by only {wholeGrowth} bytes"); // the measure sees the data
            Assert.True(large - small < wholeGrowth / 10,
                $"{check} allocated {small} bytes over small rows and {large} over large ones; reading the rows whole grew by {wholeGrowth}");
        }

        private static Transaction Transfer(decimal amount) => new()
        {
            Hash = "new-" + Guid.NewGuid().ToString("N"), FromAddress = Sender, ToAddress = "xSomeoneElse00000000000000000000001", Amount = amount, Fee = 0.0001M,
            Nonce = 1_000, Timestamp = 1_700_001_000, TransactionType = TransactionType.TX,
        };

        [Fact]
        public void WaitingRows_AreTheRowsAFindReturns_InItsOrder_WithoutTheirData()
        {
            Pool.InsertSafe(Row(TransactionType.TX, 1, amount: 1M, fee: 0.1M));
            Pool.InsertSafe(Row(TransactionType.VFX_SHIELD, 2, amount: 2M));
            Pool.InsertSafe(Row(TransactionType.VBTC_V2_WITHDRAWAL_REQUEST, 3));
            Pool.InsertSafe(Row(TransactionType.TX, 4, from: Sender.ToUpperInvariant()));  // the store's filter matches it too: kept as Find keeps it
            Pool.InsertSafe(Row(TransactionType.TX, 5, from: "xAnotherSender00000000000000000002"));
            var first = Pool.FindAll().First().Hash;
            Pool.UpdateSafe(Pool.FindAll().Select(r => { if (r.Nonce == 2) r.TransactionRating = TransactionRating.E; return r; }).ToList());

            var found = Pool.Find(x => x.FromAddress == Sender && x.Hash != first).ToList();
            var rows = TransactionData.WaitingRows(Pool, x => x.FromAddress == Sender && x.Hash != first);

            Assert.Equal(3, rows.Count);
            Assert.Equal(found.Select(f => (f.Id, f.Hash, f.FromAddress, f.TransactionType, f.Amount, f.Fee, f.Nonce, f.Signature, f.TransactionRating)),
                rows.Select(r => (r.Id, r.Hash, r.FromAddress, r.TransactionType, r.Amount, r.Fee, r.Nonce, r.Signature, r.TransactionRating)));
            Assert.All(rows, r => Assert.Null(r.WithoutData().Data));
            Assert.Equal(found.Select(f => f.Data), TransactionData.WholeRows(Pool, rows).Select(w => w.Data));
        }

        [Fact]
        public void ASendersChecks_DoNotGrowWithTheDataOfItsOtherWaitingRows()
        {
            void Fill(int chars) => FillWithUnlimitedKinds(25, chars);

            // The producer's overspend check of each transaction it takes (a plain transfer at admission: below).
            DoesNotGrowWithTheData("the producer's overspend check", Fill, () => TransactionData.DoubleSpendReplayCheck(Transfer(1M), skipDebitGuard: true).GetAwaiter().GetResult());
            DoesNotGrowWithTheData("the vBTC transfer limit", Fill, () => MempoolEvictionUtility.SenderLimitRefusal(Row(TransactionType.VBTC_V2_TRANSFER, 2_000, "{}")));
            // The large historical pool is over the sender byte limit. Exercise the checks
            // that follow that limit as well, with the very same rows.
            DoesNotGrowWithTheData("the separate vBTC transfer limit", Fill, () => MempoolEvictionUtility.KindLimitRefusal(Row(TransactionType.VBTC_V2_TRANSFER, 2_000, "{}")));
            DoesNotGrowWithTheData("the separate bridge lock limit", Fill, () => MempoolEvictionUtility.KindLimitRefusal(Row(TransactionType.VBTC_V2_BRIDGE_LOCK, 2_002, "{}")));
            DoesNotGrowWithTheData("the validator registration limit", Fill, () => MempoolEvictionUtility.SenderLimitRefusal(Row(TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, 2_001, "{}")));
            DoesNotGrowWithTheData("the bridge lock limit", Fill, () => MempoolEvictionUtility.SenderLimitRefusal(Row(TransactionType.VBTC_V2_BRIDGE_LOCK, 2_002, "{}")));
            DoesNotGrowWithTheData("the transfer rating", Fill, () => TransactionRatingService.GetTransactionRating(Transfer(1M)).GetAwaiter().GetResult());
            DoesNotGrowWithTheData("the NFT rating", Fill, () => TransactionRatingService.GetTransactionRating(Row(TransactionType.NFT_TX, 2_003, "{}")).GetAwaiter().GetResult());
            DoesNotGrowWithTheData("the name rating", Fill, () => TransactionRatingService.GetTransactionRating(Row(TransactionType.ADNR, 2_004, "{}")).GetAwaiter().GetResult());
        }

        [Fact]
        public void AtAdmission_TheOverspendCheck_DoesNotGrowWithTheDataOfTheSendersOtherWaitingRows()
        {
            // A VFX transfer shares the VFX debit with every waiting row (each pays a fee). The shields and cancels are judged
            // without their data; the requests' and creations' data is read once for the tip, not for every later check.
            void Fill(int chars) => FillWithUnlimitedKinds(25, chars);
            DoesNotGrowWithTheData("the peer admission overspend check", Fill, () => Assert.False(TransactionData.DoubleSpendReplayCheck(Transfer(1M)).GetAwaiter().GetResult()));
            DoesNotGrowWithTheData("the submit route's overspend check", Fill, () => Assert.Null(TransactionData.PendingOverspendReason(Transfer(1M))));
        }

        /// <summary>
        /// A reserve's next call is rated and judged beside its waiting ones without their Data: which call each makes is read once
        /// while it waits, whatever blocks come meanwhile.
        /// </summary>
        [Fact]
        public void AReservesNextCall_IsRatedAndJudged_WithoutTheDataOfItsWaitingOnes()
        {
            static string Call(string function, int i, int chars) => JsonConvert.SerializeObject(new { Function = function, Hash = i.ToString("x64"), Note = new string('p', chars) });
            void Fill(int chars)
            {
                Pool.DeleteAll();
                for (var i = 0; i < 50; i++) Pool.InsertSafe(Row(TransactionType.RESERVE, i, Call(i % 2 == 0 ? "CallBack()" : "Other()", i, chars), fee: Fee));
            }
            foreach (var function in new[] { "CallBack()", "Register()", "Recover()", "Other()" })
            {
                var next = Row(TransactionType.RESERVE, 2_000, Call(function, 1_000, 0), fee: Fee);
                DoesNotGrowWithTheData($"the rating of {function}", Fill, () => Assert.Equal(TransactionRating.A, TransactionRatingService.GetTransactionRating(next).GetAwaiter().GetResult()));
                DoesNotGrowWithTheData($"the overspend check of {function} after a block", Fill, () =>
                {
                    Globals.LastBlock = new Block { Height = Globals.LastBlock.Height + 1 };
                    Assert.False(TransactionData.DoubleSpendReplayCheck(next).GetAwaiter().GetResult());
                });
            }
        }

        /// <summary>
        /// The waiting token-vote check (a holder's second vote on a topic is refused at admission) finds the keys reading
        /// the votes whole finds, and reads each vote's data once while it waits, whatever blocks come meanwhile.
        /// </summary>
        [Fact]
        public void TheWaitingTokenVoteCheck_FindsTheKeysOfTheVotesReadWhole_AndReadsEachOnceWhileItWaits()
        {
            string Vote(int i, int chars) => JsonConvert.SerializeObject(new { Function = "TokenVoteTopicCast()", FromAddress = Sender, TopicUID = $"topic-{i}", Note = new string('p', chars) });
            void Fill(int chars)
            {
                Pool.DeleteAll();
                for (var i = 0; i < 25; i++)
                    Pool.InsertSafe(Row(TransactionType.NFT_TX, i, Vote(i, chars), fee: Fee));
                Pool.InsertSafe(Row(TransactionType.TX, 100, Vote(100, chars), fee: Fee)); // not a kind a vote is sent as
            }
            var probe = Row(TransactionType.NFT_TX, 999, "{}");
            DoesNotGrowWithTheData("the waiting token-vote check after a block", Fill, () =>
            {
                Globals.LastBlock = new Block { Height = Globals.LastBlock.Height + 1 };
                TransactionData.WaitingTokenVoteKeys(probe);
            });

            var readWhole = Pool.Find(x => x.FromAddress == Sender).ToList()
                .Where(p => LedgerIntegrityRules.ContractFunctionTypes.Contains(p.TransactionType))
                .Select(p => LedgerIntegrityRules.TokenVoteKey(p, Height + 1)).Where(k => k != null).ToHashSet();
            Assert.Equal(25, readWhole.Count);
            Assert.True(readWhole.SetEquals(TransactionData.WaitingTokenVoteKeys(probe)));
        }

        /// <summary>
        /// The waiting shields a VFX transfer is judged with, unread, still count: a transfer that together with them takes more
        /// than the sender holds is refused through both entry points, and one that fits is not.
        /// </summary>
        [Fact]
        public void AtAdmission_WaitingShieldsJudgedWithoutTheirData_StillCountAgainstTheBalance()
        {
            for (var i = 0; i < 4; i++)
                Pool.InsertSafe(Row(TransactionType.VFX_SHIELD, i, Padded(DataChars), amount: 2M)); // 8 of the sender's 10 VFX
            Assert.False(TransactionData.DoubleSpendReplayCheck(Transfer(1.5M)).GetAwaiter().GetResult());
            Assert.Null(TransactionData.PendingOverspendReason(Transfer(1.5M)));
            Assert.True(TransactionData.DoubleSpendReplayCheck(Transfer(2.5M)).GetAwaiter().GetResult());
            Assert.StartsWith(SameBlockDebitGuard.ReasonPrefix, TransactionData.PendingOverspendReason(Transfer(2.5M)));
        }

        /// <summary>
        /// For every kind, the guard over a pending row passed without its Data gives the verdict it gives over the row read
        /// whole, and reads it whole only for a kind whose judging reads its data (<see cref="SameBlockDebitGuard.JudgingReadsData"/>)
        /// or that may wait in vain for what its data says (<see cref="WaitingInVain.ReadsData"/>).
        /// </summary>
        [Fact]
        [Trait("Category", "CodeRules")]
        public void ForEveryKind_TheGuardOverARowWithoutItsData_GivesTheVerdictOfTheRowReadWhole()
        {
            var samples = new[]
            {
                Padded(100),
                JsonConvert.SerializeObject(new { Function = "Recover()" }),
                JsonConvert.SerializeObject(new { Function = "Register()", RecoveryAddress = "xRecovery" }),
                JsonConvert.SerializeObject(new { Function = "TransferVBTCV2()", ContractUID = "vault:1", Amount = 0.5M, ToAddress = "xTo" }),
                JsonConvert.SerializeObject(new { Function = "VBTCBridgePoolUnlock()", Allocations = new[] { new { LockId = "l", SmartContractUID = "vault:1", UnlockAmount = 0.1M } } }),
            };
            foreach (var type in Enum.GetValues<TransactionType>())
                foreach (var data in samples)
                    foreach (var amount in new[] { 1M, 4M })
                    {
                        var pending = Row(type, 1, data, amount: 6M, fee: 0.1M);
                        var tx = Transfer(amount);
                        var readWhole = 0;
                        var lazy = SameBlockDebitGuard.CheckAgainstPending(tx, new[] { new Transaction
                        {
                            Hash = pending.Hash, FromAddress = pending.FromAddress, ToAddress = pending.ToAddress, Amount = pending.Amount, Fee = pending.Fee,
                            Nonce = pending.Nonce, TransactionType = pending.TransactionType, Signature = pending.Signature, Timestamp = pending.Timestamp,
                        } }, _ => { readWhole++; return pending; });
                        Assert.Equal(SameBlockDebitGuard.CheckAgainstPending(tx, new[] { pending }), lazy);
                        if (!SameBlockDebitGuard.JudgingReadsData(type) && !WaitingInVain.ReadsData(type))
                            Assert.Equal(0, readWhole);
                    }
        }

        /// <summary>
        /// The debit guard over rows read without their Data gives the verdict it gives over the rows read whole, and reads
        /// whole only the rows it judges the transaction with (or must read to know their debits).
        /// </summary>
        [Fact]
        public void TheDebitGuardOverRowsWithoutData_GivesTheVerdictOfTheRowsReadWhole()
        {
            var shield = Row(TransactionType.VFX_SHIELD, 1, amount: 6M, fee: Fee);           // takes 6 of the sender's 10 VFX
            var cancel = Row(TransactionType.VBTC_V2_WITHDRAWAL_CANCEL, 2);                 // takes nothing
            var request = Row(TransactionType.VBTC_V2_WITHDRAWAL_REQUEST, 3, fee: Fee);     // its debits are in its data
            var create = Row(TransactionType.VBTC_V2_CONTRACT_CREATE, 4, fee: 0.4M);        // a fee: shares the VFX debit
            var booking = Row(TransactionType.VBTC_V2_PAYMENT_BOOKED, 5, fee: 0.1M);        // likewise
            foreach (var r in new[] { shield, cancel, request, create, booking }) Pool.InsertSafe(r);
            var waiting = TransactionData.WaitingRows(Pool, x => x.FromAddress == Sender);
            var readWhole = new List<string>();

            foreach (var (amount, fits) in new[] { (3M, true), (3.4M, true), (3.5M, false), (5M, false) })
            {
                var tx = Transfer(amount);
                var lazy = SameBlockDebitGuard.CheckAgainstPending(tx, waiting.Select(w => w.WithoutData()), row =>
                {
                    readWhole.Add(row.Hash);
                    return Pool.FindById(row.Id);
                });
                var whole = SameBlockDebitGuard.CheckAgainstPending(tx, Pool.Find(x => x.FromAddress == Sender).ToList());
                Assert.Equal(whole, lazy);
                Assert.Equal(fits, lazy.Ok);
                Assert.Equal(fits, TransactionData.PendingOverspendReason(tx) == null);
            }
            // The shield, the request, the creation and the booking share the VFX debit and are judged with it. The last three are
            // read whole, once (their judging reads their data); the shield is judged without its data. The cancel shares nothing
            // and is not read.
            Assert.Equal(new[] { request.Hash, create.Hash, booking.Hash }.OrderBy(h => h), readWhole.OrderBy(h => h));

            // At the next tip the booking, whose debit depends on the state, is read again, once. The request and the creation are
            // read once while they wait.
            readWhole.Clear();
            Globals.LastBlock = new Block { Height = Height + 1 };
            for (var i = 0; i < 3; i++)
                SameBlockDebitGuard.CheckAgainstPending(Transfer(3M), waiting.Select(w => w.WithoutData()), row => { readWhole.Add(row.Hash); return Pool.FindById(row.Id); });
            Assert.Equal(new[] { booking.Hash }, readWhole);
            Globals.LastBlock = new Block { Height = Height };

            // A transaction whose debit is read from its data reads whole the waiting rows whose debits are too.
            var vbtc = Row(TransactionType.VBTC_V2_TRANSFER, 9, JsonConvert.SerializeObject(new { Function = "TransferVBTCV2()", ContractUID = "vault:1", Amount = 0.1M, ToAddress = "xSomeoneElse00000000000000000000001" }));
            SameBlockDebitGuard.WaitingFacts.Clear();
            var readForVbtc = new List<string>();
            var lazyVbtc = SameBlockDebitGuard.CheckAgainstPending(vbtc, waiting.Select(w => w.WithoutData()), row => { readForVbtc.Add(row.Hash); return Pool.FindById(row.Id); });
            Assert.Equal(SameBlockDebitGuard.CheckAgainstPending(vbtc, Pool.Find(x => x.FromAddress == Sender).ToList()), lazyVbtc);
            Assert.Equal(new[] { booking.Hash }, readForVbtc);
        }

        private static (Func<long> Get, Action<long> Set)[] RuleHeights => new (Func<long>, Action<long>)[]
        {
            (() => Globals.WithdrawalEscrowHeight, h => Globals.WithdrawalEscrowHeight = h),
            (() => Globals.PrivateTxSupplyRulesHeight, h => Globals.PrivateTxSupplyRulesHeight = h),
            (() => Globals.StrictDataReaderHeight, h => Globals.StrictDataReaderHeight = h),
            (() => Globals.DataDatesAsTextHeight, h => Globals.DataDatesAsTextHeight = h),
            (() => Globals.SalePaymentsReadAsAppliedHeight, h => Globals.SalePaymentsReadAsAppliedHeight = h),
        };

        private static void WithRulesFrom(long height, Action run)
        {
            var prior = RuleHeights.Select(rule => rule.Get()).ToList();
            try { foreach (var rule in RuleHeights) rule.Set(height); run(); }
            finally { foreach (var (rule, was) in RuleHeights.Zip(prior)) rule.Set(was); }
        }

        /// <summary>Data that says for every kind what it takes: vBTC of a vault, or for a private transaction what leaves the pool.</summary>
        private static string Takes(TransactionType type) => VerifiedXCore.Privacy.PrivateTransactionTypes.IsPrivateTransaction(type)
            ? VerifiedXCore.Privacy.PrivateTxPayloadCodec.SerializeToJson(new VerifiedXCore.Models.Privacy.PrivateTxPayload { Asset = "VFX", Fee = 0.1M, VbtcTransparentAmount = 0.1M })
            : JsonConvert.SerializeObject(new { Function = "TransferVBTCV2()", ContractUID = "vault:1", Amount = 0.1M });

        /// <summary>
        /// A sender's waiting transactions are read once while they wait, by the check every peer's transaction and every submitted
        /// one is put to: whatever blocks come, its next transaction reads none of them again. Of every kind but a booking, whose
        /// debit depends on the state, and a reserve's and a caster's (a few at most).
        /// </summary>
        [Fact]
        [Trait("Category", "CodeRules")]
        public void WaitingTransactionsOfEveryKind_AreReadOnceWhileTheyWait() => WithRulesFrom(1, () =>
        {
            foreach (var type in Enum.GetValues<TransactionType>().Where(t => t is not (TransactionType.VBTC_V2_PAYMENT_BOOKED or TransactionType.RESERVE or TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK)))
            {
                Pool.DeleteAll();
                var from = VerifiedXCore.Privacy.PrivateTransactionTypes.IsZkAuthorizedPrivate(type) ? VerifiedXCore.Privacy.PrivacyConstants.ShieldedPoolAddress : Sender;
                for (var i = 0; i < 5; i++) Pool.InsertSafe(Row(type, i, Takes(type), fee: Fee, from: from));
                var next = Row(type, 100, Takes(type), fee: Fee, from: from);
                long ReadAfterABlock()
                {
                    Globals.LastBlock = new Block { Height = Globals.LastBlock.Height + 1 };
                    var before = SameBlockDebitGuard.WaitingReadsForTests;
                    TransactionData.DoubleSpendReplayCheck(next).GetAwaiter().GetResult();
                    TransactionData.PendingOverspendReason(next);
                    return SameBlockDebitGuard.WaitingReadsForTests - before;
                }
                // A private vBTC transfer takes nothing that is counted, and is compared with none.
                Assert.Equal((type, SameBlockDebitGuard.DebitsReadData(type) && type != TransactionType.VBTC_V2_PRIVATE_TRANSFER ? 5 : 0), (type, ReadAfterABlock()));
                for (var block = 0; block < 3; block++) Assert.Equal((type, 0), (type, ReadAfterABlock()));
            }
        });

        /// <summary>What was read of a waiting transaction before the height of a rule its Data is read by is read again from that height, once.</summary>
        [Fact]
        public void AWaitingTransaction_IsReadAgainFromTheHeightOfARuleItsDataIsReadBy() => WithRulesFrom(long.MaxValue, () =>
        {
            foreach (var rule in RuleHeights)
            {
                Pool.DeleteAll();
                Pool.InsertSafe(Row(TransactionType.NFT_SALE, 1, Takes(TransactionType.NFT_SALE), fee: Fee));
                rule.Set(Globals.LastBlock.Height + 4);
                var read = new List<long>();
                for (var block = 0; block < 5; block++)
                {
                    Globals.LastBlock = new Block { Height = Globals.LastBlock.Height + 1 };
                    var before = SameBlockDebitGuard.WaitingReadsForTests;
                    TransactionData.DoubleSpendReplayCheck(Transfer(1M)).GetAwaiter().GetResult();
                    read.Add(SameBlockDebitGuard.WaitingReadsForTests - before);
                }
                Assert.Equal(new long[] { 1, 0, 1, 0, 0 }, read);
                rule.Set(long.MaxValue);
            }
        });

        /// <summary>
        /// More than there is room to keep are read once for each tip, as before, not for each transaction: requests that draw on
        /// ten vaults each, as many as the pool takes.
        /// </summary>
        [Fact]
        public void MoreWaitingTransactionsThanAreKept_AreReadOnceForATip() => WithRulesFrom(1, () =>
        {
            var data = JsonConvert.SerializeObject(new
            {
                Function = VerifiedXCore.Bitcoin.Services.VBTCService.MultiWithdrawalFunction,
                Inputs = Enumerable.Range(0, 10).Select(i => new { SCUID = new string((char)('a' + i), 200) + ":1", Amount = 0.00001M }),
            });
            Pool.InsertSafe(Enumerable.Range(0, 5_000).Select(i => Row(TransactionType.VBTC_V2_WITHDRAWAL_REQUEST, i, data, fee: 0.00001M)).ToList());
            for (var block = 0; block < 2; block++)
            {
                Globals.LastBlock = new Block { Height = Globals.LastBlock.Height + 1 };
                TransactionData.DoubleSpendReplayCheck(Transfer(1M)).GetAwaiter().GetResult();
                var before = SameBlockDebitGuard.WaitingReadsForTests;
                TransactionData.DoubleSpendReplayCheck(Transfer(1M)).GetAwaiter().GetResult();
                Assert.Equal(0, SameBlockDebitGuard.WaitingReadsForTests - before);
            }
        });

        /// <summary>What a waiting request takes is not kept when it could not be read: it is read again at the next tip, and counts then.</summary>
        [Fact]
        public void AWaitingRequestThatCouldNotBeRead_IsReadAgainAtTheNextTip()
        {
            var escrow = Globals.WithdrawalEscrowHeight;
            Globals.WithdrawalEscrowHeight = 1;
            try
            {
                string Request(decimal amount) => JsonConvert.SerializeObject(new { Function = "VBTCWithdrawalRequest()", ContractUID = "vault:1", Amount = amount });
                SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
                {
                    SmartContractUID = "vault:1", ContractData = "c", OwnerAddress = "xOwner", MinterAddress = "xOwner",
                    SCStateTreiTokenizationTXes = new List<SmartContractStateTreiTokenizationTX> { new() { FromAddress = "+", ToAddress = Sender, Amount = 1M } },
                });
                var waits = Row(TransactionType.VBTC_V2_WITHDRAWAL_REQUEST, 1, Request(0.7M), fee: Fee);
                var next = Row(TransactionType.VBTC_V2_WITHDRAWAL_REQUEST, 2, Request(0.4M), fee: Fee);
                Transaction Listed() => new() { Hash = waits.Hash, FromAddress = Sender, Fee = Fee, Nonce = 1, TransactionType = waits.TransactionType };
                var cutShort = Listed();
                cutShort.Data = waits.Data[..20];

                Assert.True(SameBlockDebitGuard.CheckAgainstPending(next, new[] { Listed() }, _ => cutShort).Ok);
                Globals.LastBlock = new Block { Height = Height + 1 };
                Assert.False(SameBlockDebitGuard.CheckAgainstPending(next, new[] { Listed() }, _ => waits).Ok);
            }
            finally { Globals.WithdrawalEscrowHeight = escrow; }
        }

        /// <summary>
        /// For a kind <see cref="SameBlockDebitGuard.DebitsReadData"/> leaves out, a transaction's debits are the same with and
        /// without its Data; for one it names (a sale aside), its VFX debit is. The guard relies on both to pass rows over unread.
        /// </summary>
        [Fact]
        public void TheKindsWhoseDebitsAreReadFromTheirData_AreTheOnesTheGuardReadsWhole()
        {
            var samples = new[]
            {
                JsonConvert.SerializeObject(new { Function = "TransferVBTCV2()", ContractUID = "vault:1", Amount = 0.5M, ToAddress = "xTo" }),
                JsonConvert.SerializeObject(new[] { new { Function = "TransferCoin()", ContractUID = "v1:1", Amount = 0.5M } }),
                JsonConvert.SerializeObject(new { Function = "TransferCoinMulti()", Inputs = new[] { new { SCUID = "v1:1", FromAddress = Sender, Amount = 0.5M } } }),
                JsonConvert.SerializeObject(new { Function = "TokenTransfer()", ContractUID = "tok:1", FromAddress = Sender, Amount = 5M }),
                JsonConvert.SerializeObject(new { Function = "Sale_Complete()", Transactions = new[] { new { Amount = 1M, Fee = 0M, Data = "1/2" } } }),
                JsonConvert.SerializeObject(new { Function = "VBTCBridgeLock()", ContractUID = "vault:1", Amount = 0.5M }),
                JsonConvert.SerializeObject(new { Function = "Withdraw()", ContractUID = "vault:1", Amount = 0.5M, Inputs = new[] { new { SCUID = "vault:1", Amount = 0.5M } } }),
                JsonConvert.SerializeObject(new { kind = "shield", vbtc_uid = "vault:1", vbtc_amt = 0.5M, VbtcContractUid = "vault:1", VbtcTransparentAmount = 0.5M }),
            };
            foreach (var type in Enum.GetValues<TransactionType>())
                foreach (var data in samples)
                {
                    var with = Row(type, 1, data, amount: 1M, fee: 0.1M);
                    var without = Row(type, 1, data, amount: 1M, fee: 0.1M);
                    without.Data = null;
                    var withDebits = SameBlockDebitGuard.GetDebits(with, Height + 1);
                    var withoutDebits = SameBlockDebitGuard.GetDebits(without, Height + 1);
                    if (!SameBlockDebitGuard.DebitsReadData(type))
                        Assert.Equal(withoutDebits, withDebits);
                    else if (type != TransactionType.NFT_SALE)
                        Assert.Equal(withoutDebits.Where(d => d.Key.Kind == SameBlockDebitGuard.LedgerKind.Native),
                            withDebits.Where(d => d.Key.Kind == SameBlockDebitGuard.LedgerKind.Native));
                }
        }

        /// <summary>
        /// A value read against one tip is not kept once the tip has moved, or a block's state has been applied, since the
        /// read began; what was kept is dropped when either happens; a full cache starts again rather than refusing for good.
        /// </summary>
        [Fact]
        public void ThePerTipCache_KeepsAValueOnlyForTheStateItWasReadAgainst()
        {
            var cache = new PerTipCache<string>();
            Assert.Null(cache.Get("row-1", out var readAt));
            cache.Put("row-1", "read at 5000", readAt);
            Assert.Equal("read at 5000", cache.Get("row-1", out _));

            // The tip moves between the read and the keep: not kept.
            Assert.Null(cache.Get("row-2", out var before));
            Globals.LastBlock = new Block { Height = Height + 1, Hash = "next" };
            cache.Put("row-2", "read at 5000", before);
            Assert.Null(cache.Get("row-2", out _));
            Assert.Null(cache.Get("row-1", out _));                                // dropped with the tip it was read at

            // The new tip's state is applied between the read and the keep (the tip moves before its state is applied).
            Assert.Null(cache.Get("row-3", out var beforeApply));
            CacheTip.StateApplied();
            cache.Put("row-3", "read before the apply", beforeApply);
            Assert.Null(cache.Get("row-3", out var afterApply));
            cache.Put("row-3", "read after the apply", afterApply);
            Assert.Equal("read after the apply", cache.Get("row-3", out _));
            CacheTip.StateApplied();
            Assert.Null(cache.Get("row-3", out _));                                // dropped once another block's state is applied

            // Through a block's own apply: a value read before it is not kept after it, nor one kept before it used.
            Assert.Null(cache.Get("row-4", out var beforeBlock));
            cache.Put("row-4", "read before the block", beforeBlock);
            Assert.Equal("read before the block", cache.Get("row-4", out var stillBefore));
            BlockValidatorService.ApplyStateAsync(new Block { Height = Height + 1, Hash = "next", Timestamp = TimeUtil.GetTime(), Transactions = new List<Transaction>() })
                .GetAwaiter().GetResult();
            Assert.Null(cache.Get("row-4", out _));
            cache.Put("row-5", "read before the block", stillBefore);
            Assert.Null(cache.Get("row-5", out _));

            // Full: one more starts it again, so it keeps working while rows come and go.
            cache.Get(null, out var now);
            for (var i = 0; i < PerTipCache<string>.Capacity; i++) cache.Put("fill-" + i, "x", now);
            Assert.Equal(2 * Globals.MaxMempoolEntries, cache.Count);
            cache.Put("one-more", "y", now);
            Assert.Equal(1, cache.Count);
            Assert.Equal("y", cache.Get("one-more", out _));
            Globals.LastBlock = new Block { Height = Height };
        }

        [Fact]
        public void ASenderPastTheTransferRating_HasItsRowsLoweredOnce_AndNotReadWholeAgain()
        {
            void Fill(int chars)
            {
                Pool.DeleteAll();
                for (var i = 0; i < 52; i++)
                    Pool.InsertSafe(Row(TransactionType.TX, i, Padded(chars), amount: 0.0001M));
                Assert.Equal(TransactionRating.F, TransactionRatingService.GetTransactionRating(Transfer(0.0001M)).GetAwaiter().GetResult());
                Assert.All(Pool.Find(x => x.FromAddress == Sender).ToList(), r => Assert.Equal(TransactionRating.E, r.TransactionRating));
            }

            // Rated again: still F, the rows stay lowered, and they are not read whole again.
            var again = TransactionRating.A;
            DoesNotGrowWithTheData("rating again", Fill, () => again = TransactionRatingService.GetTransactionRating(Transfer(0.0001M)).GetAwaiter().GetResult());
            Assert.Equal(TransactionRating.F, again);
            Assert.All(Pool.Find(x => x.FromAddress == Sender).ToList(), r => Assert.Equal(TransactionRating.E, r.TransactionRating));
        }
    }
}
