using System;
using System.Collections.Generic;
using System.IO;
using VerifiedXCore;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Follow-up hardening: signed-share evidence must outlive the in-memory tracker (24h expiry,
    /// lost on restart). A signed Bitcoin transaction never stops being broadcastable, so the
    /// cancellation guard and the "different tx for the same withdrawal" guard read a durable record.
    /// </summary>
    [Collection("DbContextSequential")]
    public class FrostSignedEvidenceTests : IDisposable
    {
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath;

        public FrostSignedEvidenceTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"signedev_test_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            _priorCustomPath = Globals.CustomPath;
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
            FrostWithdrawalSigningTracker.ResetForTests();
        }

        public void Dispose()
        {
            FrostWithdrawalSigningTracker.ResetForTests();
            try { DbContext.CloseDB(); } catch { }
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        [Fact]
        public void Record_Get_Upsert_Delete()
        {
            Assert.Null(FrostSignedWithdrawalEvidence.Get("sc", "wrh"));
            Assert.True(FrostSignedWithdrawalEvidence.Record("sc", "wrh", "AABB", new[] { "Tx1:0", "tx2:1" }));

            var e = FrostSignedWithdrawalEvidence.Get("sc", "wrh");
            Assert.NotNull(e);
            Assert.Equal("aabb", e!.BtcTxId);
            Assert.Equal(new List<string> { "tx1:0", "tx2:1" }, e.Outpoints);

            Assert.True(FrostSignedWithdrawalEvidence.Record("sc", "wrh", "ccdd", new[] { "tx3:0" }));
            Assert.Equal("ccdd", FrostSignedWithdrawalEvidence.Get("sc", "wrh")!.BtcTxId);

            Assert.True(FrostSignedWithdrawalEvidence.Delete("sc", "wrh"));
            Assert.Null(FrostSignedWithdrawalEvidence.Get("sc", "wrh"));
        }

        [Fact]
        public void TrackerCompletion_WritesDurableEvidence_ThatSurvivesTrackerReset()
        {
            FrostWithdrawalSigningTracker.RecordSigningStarted("sc", "wrh", "s0", 0, "aa11", new List<string> { "aa11" });
            FrostWithdrawalSigningTracker.RecordSigningCompleted("sc", "wrh", "s0", 0, "aa11", new List<string> { "txid:0" }, "btc-txid");
            Assert.True(FrostWithdrawalSigningTracker.HasSignedTransaction("sc", "wrh"));

            // Simulate restart / 24h expiry of the in-memory tracker.
            FrostWithdrawalSigningTracker.ResetForTests();
            Assert.True(FrostWithdrawalSigningTracker.HasSignedTransaction("sc", "wrh"));   // durable
            Assert.False(FrostWithdrawalSigningTracker.HasSignedTransaction("sc", "other"));
        }

        /// <summary>
        /// Whether this validator signed for a withdrawal is found by the request's hash, not by reading what it signed for the
        /// vault: signed, signed under another spelling, and not signed. Counted at the database.
        /// </summary>
        [Fact]
        public void ALookUp_ReadsOnlyThePaymentsOwnRecords()
        {
            static string Request(int i) => i.ToString("x").PadLeft(62, '0') + "ab";
            var records = DbContext.DB_vBTC.GetCollection<FrostSignedWithdrawalEvidence>(FrostSignedWithdrawalEvidence.CollectionName);
            records.InsertBulk(Enumerable.Range(0, 300).Select(i => new FrostSignedWithdrawalEvidence { ScUID = "sc", VaultUID = i % 2 == 0 ? "sc" : null, WithdrawalRequestHash = i % 3 == 0 ? $" {Request(i).ToUpperInvariant()} " : Request(i), BtcTxId = "tx" + i, Timestamp = i }));
            var reads = BridgeStoreReads.OpenSigningRecords();
            foreach (var (asked, signed, most) in new[] { (Request(4), "tx4", 1), (Request(6), "tx6", 2), (Request(9).ToUpperInvariant(), "tx9", 2), (Request(999), null, 0) })
            {
                var read = reads.During(() => Assert.Equal(signed, FrostSignedWithdrawalEvidence.Get("sc", asked)?.BtcTxId));
                var told = string.Join(Environment.NewLine, read);
                Assert.True(BridgeStoreReads.Full(read, filtered: false).Count == 0, told);
                Assert.True(read.Count > 0 && read.Sum(r => r.Records) <= most, told);
                BridgeStoreReads.AllByThePayment(read);
            }
            var again = reads.During(() => Assert.True(FrostSignedWithdrawalEvidence.Record("sc", Request(4), "tx4", null)));
            Assert.Equal(1, again.Sum(r => r.Records));
            Assert.Empty(BridgeStoreReads.Full(again, filtered: false));
            BridgeStoreReads.AllByThePayment(again);
        }

        /// <summary>A payment's records are those that judging every record of the vault gives, for references of every form, with and without the index.</summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void APaymentsRecords_AreWhatJudgingEveryRecordGives(bool indexed)
        {
            var hash = string.Concat(Enumerable.Repeat("0a1B2c3D", 8));
            var burn = new string('e', 64);
            var exit = VerifiedXCore.Bitcoin.FROST.FrostSigningAuthorization.BtcExitPrefix;
            var references = new[] { hash, hash.ToLowerInvariant(), hash.ToUpperInvariant(), $" {hash}\t", "0x" + hash, hash[..63], hash + "0", hash[..63] + "\u0131", "\u200b" + hash, hash.Replace('B', '\uff22'),
                exit + burn + "_a", exit + "0x" + burn + "_a", exit + burn[..16] + "_a", exit.ToUpperInvariant() + burn + "_a", "request-1", " Request-1", "\u017f", "s", "", " ", null };
            var records = DbContext.DB_vBTC.GetCollection<FrostSignedWithdrawalEvidence>(FrostSignedWithdrawalEvidence.CollectionName);
            foreach (var recorded in references)
                foreach (var (uid, vault) in new[] { ("sc", (string?)null), ("SC", null), ("other", "sc"), ("other", null), ("sc2", "sc2") })
                    records.Insert(new FrostSignedWithdrawalEvidence { ScUID = uid, VaultUID = vault, WithdrawalRequestHash = recorded!, BtcTxId = "t", Timestamp = 1 });
            var all = records.FindAll().ToList();
            var (found, without) = (0, 0);
            if (!indexed) // taken away just before each of its queries: a look-up makes the index it does not find
                BridgeStoreReads.OpenSigningRecords().BeforeQuery = _ => { if (DbContext.DB_vBTC.GetCollection(FrostSignedWithdrawalEvidence.CollectionName).DropIndex("RequestInAnySpelling")) without++; };
            foreach (var asked in references.Where(r => !string.IsNullOrEmpty(r)))
                foreach (var uid in new[] { "sc", "SC", "sc2", "nobody" })
                {
                    bool Is(string? of) => string.Equals(of, uid, StringComparison.OrdinalIgnoreCase); // as the database compares
                    var expected = all.Where(r => (Is(r.ScUID) || Is(r.VaultUID)) && FrostSignedWithdrawalEvidence.SamePayment(r.WithdrawalRequestHash, asked!)).Select(r => r.Id).OrderBy(i => i).ToList();
                    Assert.Equal(expected, FrostSignedWithdrawalEvidence.ForPayment(uid, asked!, throwIfUnreadable: true).Select(r => r.Id).OrderBy(i => i));
                    found += expected.Count;
                }
            Assert.True(found > 100, $"{found}");
            Assert.Equal(!indexed, without > 0);
        }

        [Fact]
        public void EmptyKeys_AreIgnored()
        {
            Assert.False(FrostSignedWithdrawalEvidence.Record("", "wrh", "x", null));
            Assert.False(FrostSignedWithdrawalEvidence.Record("sc", "", "x", null));
            Assert.Null(FrostSignedWithdrawalEvidence.Get("", ""));
        }
    }
}
