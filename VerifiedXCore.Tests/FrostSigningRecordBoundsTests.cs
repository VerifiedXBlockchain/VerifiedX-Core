using System;
using System.Collections.Generic;
using System.Linq;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The signing records a validator keeps had a day's retention and no bound on their number, and the answers of the
    /// pin-reclaim check were kept for every pin ever looked at, for as long as the node ran. Both are bounded now, and
    /// neither bound can drop what a payment being signed needs.
    /// </summary>
    [Collection("DbContextSequential")]
    public class FrostSigningRecordBoundsTests : IDisposable
    {
        private const string Vault = "vbtc-record-bounds";
        private readonly int _priorMax = FrostWithdrawalSigningTracker.MaxRecords;

        public FrostSigningRecordBoundsTests()
        {
            FrostWithdrawalSigningTracker.ResetForTests();
            FrostWithdrawalSigningTracker.MaxRecords = 4;
        }

        public void Dispose()
        {
            FrostWithdrawalSigningTracker.MaxRecords = _priorMax;
            FrostWithdrawalSigningTracker.AfterRecordFoundForTests = null;
            FrostWithdrawalSigningTracker.ResetForTests();
        }

        private static (bool Blocked, string Reason) Start(string payment, string sighash = "aa11") =>
            FrostWithdrawalSigningTracker.TryBeginSigning(Vault, payment, "session-" + payment, 0, sighash, new List<string> { sighash });

        [Fact]
        public void At_the_limit_a_record_no_payment_needs_gives_way_and_one_a_payment_needs_never_does()
        {
            Assert.Equal(4_096, _priorMax);

            // Two payments signed (open on chain), one being signed now, one whose ceremony failed.
            foreach (var p in new[] { "signed-1", "signed-2" })
            {
                Assert.False(Start(p).Blocked);
                FrostWithdrawalSigningTracker.RecordSigningCompleted(Vault, p, "session-" + p, 0, "aa11");
            }
            Assert.False(Start("in-progress").Blocked);
            Assert.False(Start("failed").Blocked);
            FrostWithdrawalSigningTracker.RecordSigningFailed(Vault, "failed", "session-failed", 0);
            Assert.Equal(4, FrostWithdrawalSigningTracker.RecordCount);

            // A fifth payment: the failed one gives way.
            Assert.False(Start("fifth").Blocked);
            Assert.Equal(4, FrostWithdrawalSigningTracker.RecordCount);

            // A sixth: every record left is needed (two signed and open, two being signed). Refused, nothing dropped.
            var refused = Start("sixth");
            Assert.True(refused.Blocked);
            Assert.Equal(FrostWithdrawalSigningTracker.NoRoomReason, refused.Reason);
            Assert.Equal(4, FrostWithdrawalSigningTracker.RecordCount);
            // The signed ones still refuse a different transaction for their payment: their records were kept.
            Assert.True(Start("signed-1", "bb22").Blocked);

            // Once the chain has finished a signed payment, its record gives way.
            Assert.Equal(1, FrostWithdrawalSigningTracker.MakeRoom(TimeUtil.GetTime(), (_, payment) => payment == "signed-2"));
            Assert.False(Start("sixth").Blocked);
        }

        /// <summary>
        /// A payment has one set of records however its vault and its reference are spelled: the look-ups behind a
        /// signing start take a UID in another letter case, or with characters that are not shown, for the UID, so each
        /// spelling made a record of its own, and one payment filled every place.
        /// </summary>
        [Fact]
        public void A_payment_named_in_other_spellings_has_the_one_record()
        {
            FrostWithdrawalSigningTracker.MaxRecords = 4_096;
            Assert.False(Start("payment-1").Blocked);
            FrostWithdrawalSigningTracker.RecordSigningCompleted(Vault, "payment-1", "session-payment-1", 0, "aa11");
            Assert.Equal(1, FrostWithdrawalSigningTracker.RecordCount);

            var spellings = new[] { Vault.ToUpperInvariant(), "Vbtc-Record-Bounds", Vault.Insert(4, "\u200d"), Vault + "\u200b\u200c", "\ufeff" + Vault };
            foreach (var vault in spellings)
            {
                // The same transaction again finds the record; another transaction for the payment is refused by it.
                Assert.False(FrostWithdrawalSigningTracker.TryBeginSigning(vault, "payment-1", "session-again", 0, "aa11", new List<string> { "aa11" }).Blocked);
                Assert.True(FrostWithdrawalSigningTracker.TryBeginSigning(vault, "payment-1", "session-other", 0, "bb22", new List<string> { "bb22" }).Blocked);
                Assert.True(FrostWithdrawalSigningTracker.TryBeginSigning(vault, "PAYMENT-1\u200d", "session-other", 0, "bb22", new List<string> { "bb22" }).Blocked);
            }
            Assert.Equal(1, FrostWithdrawalSigningTracker.RecordCount);

            // Another vault, and another payment of this one, have records of their own.
            Assert.False(FrostWithdrawalSigningTracker.TryBeginSigning(Vault + "-2", "payment-1", "s", 0, "cc33", new List<string> { "cc33" }).Blocked);
            Assert.False(Start("payment-2", "dd44").Blocked);
            Assert.Equal(3, FrostWithdrawalSigningTracker.RecordCount);
        }

        /// <summary>One payment holds no more records than a payment has transactions; the rest stay free for other payments.</summary>
        [Fact]
        public void One_payment_holds_no_more_records_than_a_payment_has()
        {
            FrostWithdrawalSigningTracker.MaxRecords = 4_096;
            var per = FrostWithdrawalSigningTracker.MaxRecordsPerPayment;
            (bool Blocked, string Reason) StartScoped(int i) => FrostWithdrawalSigningTracker.TryBeginSigning(Vault, "payment-1", "session-" + i, 0,
                "aa" + i.ToString("x4"), new List<string> { "aa" + i.ToString("x4") }, transactionScope: "tx" + i);

            for (var i = 0; i < per; i++) Assert.False(StartScoped(i).Blocked, "transaction " + i);
            Assert.Equal(per, FrostWithdrawalSigningTracker.RecordCount);

            var refused = StartScoped(per);
            Assert.True(refused.Blocked);
            Assert.Equal(FrostWithdrawalSigningTracker.PaymentFullReason, refused.Reason);
            Assert.Equal(per, FrostWithdrawalSigningTracker.RecordCount);

            // A transaction it already has a record for is found, and another payment starts.
            Assert.False(StartScoped(0).Blocked);
            Assert.False(Start("payment-2", "dd44").Blocked);
        }

        /// <summary>Starts for different payments at once: the records made never pass the limit.</summary>
        [Fact]
        public void Starts_at_once_never_make_more_records_than_the_limit()
        {
            System.Threading.Tasks.Parallel.For(0, 64, i => Start("parallel-" + i));
            Assert.Equal(4, FrostWithdrawalSigningTracker.RecordCount);

            // A record dropped to make room is taken afresh by the next start for its payment, which then records as before.
            FrostWithdrawalSigningTracker.ResetForTests();
            Assert.False(Start("dropped").Blocked);
            FrostWithdrawalSigningTracker.RecordSigningFailed(Vault, "dropped", "session-dropped", 0);
            for (var i = 0; i < 3; i++) Assert.False(Start("other-" + i).Blocked);
            Assert.False(Start("newcomer").Blocked);                                     // the failed one gave way
            Assert.Equal(4, FrostWithdrawalSigningTracker.RecordCount);
            FrostWithdrawalSigningTracker.RecordSigningCompleted(Vault, "newcomer", "session-newcomer", 0, "aa11");
            Assert.True(Start("newcomer", "bb22").Blocked);                              // its signed input holds
        }

        /// <summary>
        /// A start that found its record held went on to take it without the capacity lock; if another start's room-making
        /// dropped it in between, it was made again past the limit. Now it is made only where there is room: with none, the
        /// start is refused, and a failure reported for a dropped record makes none.
        /// </summary>
        [Fact]
        public void A_start_whose_record_is_dropped_while_it_looks_makes_no_record_past_the_limit()
        {
            Assert.False(Start("raced").Blocked);
            FrostWithdrawalSigningTracker.RecordSigningFailed(Vault, "raced", "session-raced", 0); // a record no payment needs
            for (var i = 0; i < 3; i++) Assert.False(Start("busy-" + i).Blocked);
            Assert.Equal(4, FrostWithdrawalSigningTracker.RecordCount);
            try
            {
                FrostWithdrawalSigningTracker.AfterRecordFoundForTests = _ =>
                {
                    FrostWithdrawalSigningTracker.AfterRecordFoundForTests = null;
                    Assert.False(Start("newcomer").Blocked);                            // takes the failed record's place
                };
                var raced = Start("raced");                                             // found its record, then lost it
                Assert.True(raced.Blocked);
                Assert.Equal(FrostWithdrawalSigningTracker.NoRoomReason, raced.Reason);
                Assert.Equal(4, FrostWithdrawalSigningTracker.RecordCount);

                FrostWithdrawalSigningTracker.RecordSigningFailed(Vault, "raced", "session-raced", 0);
                Assert.Equal(4, FrostWithdrawalSigningTracker.RecordCount);
            }
            finally { FrostWithdrawalSigningTracker.AfterRecordFoundForTests = null; }
        }

        [Fact]
        public void A_refused_start_leaves_no_record_behind()
        {
            // A transaction signed and outstanding for one payment holds the vault's coins (one per contract before the
            // concurrency height): a start for another payment on other coins is refused before anything is recorded.
            FrostWithdrawalSigningTracker.RecordSigningCompleted(Vault, "paid", "session-paid", 0, "aa11", new List<string> { "txid1:0" }, "btc-txid-1");
            var before = FrostWithdrawalSigningTracker.RecordCount;

            var refused = FrostWithdrawalSigningTracker.TryBeginSigning(Vault, "other", "session-other", 0, "bb22", null, new List<string> { "txid9:0" });
            Assert.True(refused.Blocked);
            Assert.Equal(before, FrostWithdrawalSigningTracker.RecordCount);
        }

        [Fact]
        public async System.Threading.Tasks.Task The_reclaim_answers_too_old_to_be_used_are_swept()
        {
            var root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"reclaim_cache_{Guid.NewGuid():N}") + System.IO.Path.DirectorySeparatorChar;
            System.IO.Directory.CreateDirectory(root);
            var priorPath = Globals.CustomPath;
            Globals.CustomPath = root;
            VerifiedXCore.Data.DbContext.Initialize();
            try
            {
                var now = TimeUtil.GetTime();
                FrostStartup.PruneReclaimCache(long.MaxValue / 2);
                // Asked through the check the public pin route and a blocked start both use (no withdrawal row: no lookup).
                for (var i = 0; i < 3; i++)
                    await FrostStartup.IsPinReclaimableAsync(new FrostWithdrawalSigningTracker.ContractPinInfo { ScUID = Vault, WithdrawalRequestHash = "pin-" + i, BtcTxId = "tx-" + i, PinnedAt = now });
                Assert.Equal(3, FrostStartup.ReclaimCacheCount);

                Assert.Equal(0, FrostStartup.PruneReclaimCache(now));                   // still usable: kept
                Assert.Equal(3, FrostStartup.PruneReclaimCache(now + 60));              // too old to be read: swept
                Assert.Equal(0, FrostStartup.ReclaimCacheCount);
            }
            finally
            {
                try { VerifiedXCore.Data.DbContext.CloseDB(); } catch { }
                Globals.CustomPath = priorPath;
                try { System.IO.Directory.Delete(root, recursive: true); } catch { }
            }
        }
    }
}
