using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using LiteDB;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Whether a Bitcoin transaction paid a bridge exit or completed a withdrawal is found by an index on the transactions the
    /// records name, and is what judging every record gives: whatever text a record holds, which is also written as before.
    /// </summary>
    [Collection("DbContextSequential")]
    public class PaidByBitcoinTxTests : IDisposable
    {
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;

        public PaidByBitcoinTxTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"paid_by_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
        }

        public void Dispose()
        {
            try { DbContext.CloseDB(); } catch { }
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private static string Txid(int i) => i.ToString("x").PadLeft(64, '0');
        private static string Many(int from, int count, string between = ",") => string.Join(between, Enumerable.Range(from, count).Select(Txid));

        /// <summary>What a record can hold as the Bitcoin transactions of an exit: null, nothing, one, several, separated in each way, in capitals, failed, and texts no exit has.</summary>
        private static readonly string?[] Texts =
        {
            null, "", " ", ",", " , ; ", Txid(1), Txid(2).ToUpperInvariant(), Txid(3) + "," + Txid(4), Txid(5) + ";" + Txid(6) + " " + Txid(7), " " + Txid(8) + "\t", ",," + Txid(9) + ",",
            "FAILED:expired@9", "FAILED:" + Txid(10), "failed:" + Txid(11), "FAILED:x," + Txid(12), "x," + new string('b', 200), "y," + new string('c', 201), new string('d', 5_000) + "," + Txid(13),
            Many(100, 60), Many(200, 200, ", "), Many(400, 40, " ; "), Many(600, 300), string.Join(",", Enumerable.Range(0, 5_000)), "%", "_", "|long", "-", "\u200b", "a\u00adb", "\u0130", "\0", "'\"\\", "@0", "|", ":",
            Txid(1), Txid(1) + "," + Txid(1), // named by two exits, and twice by one
        };

        private static readonly string[] Asked = Texts.Where(t => t != null).SelectMany(t => t!.Split(',', ';', ' ').Prepend(t).Append(t.Trim())).Select(t => t.Trim().ToLowerInvariant())
            .Concat(new[] { Txid(0), Txid(999), "", "expired@9", "ab", "i", "aa", new string('d', 4_999), Txid(5)[..63] }).Distinct(StringComparer.Ordinal).ToArray();

        /// <summary>The answer from before the index: every record read.</summary>
        private static HashSet<string> OfEveryExit()
        {
            var set = new HashSet<string>(StringComparer.Ordinal);
            foreach (var exit in VBTCBridgeBtcExitState.GetCollection().FindAll())
            {
                if (string.IsNullOrWhiteSpace(exit.BtcTxHash) || exit.IsFailedRecord) continue;
                foreach (var part in exit.BtcTxHash.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries)) set.Add(part.Trim().ToLowerInvariant());
            }
            return set;
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void WhatPaidAnExit_IsWhatReadingEveryExitFinds(bool indexed)
        {
            // Inserted without a transaction and completed with it, as a block does; and inserted with it.
            for (var i = 0; i < Texts.Length; i++)
            {
                Assert.True(VBTCBridgeBtcExitState.TryInsert(new VBTCBridgeBtcExitState { BaseBurnTxHash = "0x" + Txid(1_000 + i) }));
                VBTCBridgeBtcExitState.MarkComplete("0x" + Txid(1_000 + i), Texts[i]!);
                var kept = VBTCBridgeBtcExitState.GetByBurnHash(Txid(1_000 + i))!;
                Assert.True(kept.IsComplete);                                                     // the write went through
                Assert.Equal(string.IsNullOrWhiteSpace(Texts[i]) ? "" : Texts[i]!.Trim(), (kept.BtcTxHash ?? "").Trim());
                Assert.True(VBTCBridgeBtcExitState.TryInsert(new VBTCBridgeBtcExitState { BaseBurnTxHash = "0x" + Txid(2_000 + i), BtcTxHash = Texts[i] }));
            }
            var exits = DbContext.DB_VBTCWithdrawalRequests.GetCollection(VBTCBridgeBtcExitState.CollectionName);
            if (!indexed) Assert.True(exits.DropIndex(VBTCBridgeBtcExitState.PaidByIndexName));   // a node on which it could not be made
            var paid = OfEveryExit();
            Assert.Equal(Asked.Where(paid.Contains).OrderBy(t => t, StringComparer.Ordinal), CompletedWithdrawalConfirmation.BridgeExitTxIds(Asked).OrderBy(t => t, StringComparer.Ordinal));
            foreach (var one in Asked)
                Assert.True(paid.Contains(one) == CompletedWithdrawalConfirmation.BridgeExitTxIds(new[] { one }).Contains(one), one[..Math.Min(80, one.Length)]);
            Assert.Contains(Txid(899), CompletedWithdrawalConfirmation.BridgeExitTxIds(new[] { Txid(899) })); // in a text of more ids than are keyed one by one
            // Made over the records there are, as on a node that starts with this release.
            if (indexed) return;
            Assert.True(exits.EnsureIndex(VBTCBridgeBtcExitState.PaidByIndexName, BsonExpression.Create(VBTCBridgeBtcExitState.PaidByIndexExpression)));
            foreach (var one in Asked)
                Assert.True(paid.Contains(one) == CompletedWithdrawalConfirmation.BridgeExitTxIds(new[] { one }).Contains(one), one[..Math.Min(80, one.Length)]);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void WhichWithdrawalATransactionCompleted_IsWhatReadingEveryRowFinds(bool indexed)
        {
            var rows = VBTCWithdrawalRequest.GetVBTCWithdrawalRequestDb()!;
            var n = 0;
            foreach (var text in Texts)
                foreach (var completed in new[] { true, false })
                    rows.Insert(new VBTCWithdrawalRequest { RequestorAddress = "xA", OriginalUniqueId = "u" + n, SmartContractUID = "v:1", TransactionHash = "request-" + n++, IsCompleted = completed, BTCTxHash = text });
            Assert.Equal(n, rows.Count());
            if (!indexed) Assert.True(DbContext.DB_VBTCWithdrawalRequests.GetCollection(DbContext.RSRV_VBTC_WITHDRAWAL_REQUESTS).DropIndex(VBTCWithdrawalRequest.CompletedTxidIndexName));
            var all = rows.Query().Where(x => x.IsCompleted && x.BTCTxHash != null).ToList();
            var found = 0;
            foreach (var asked in Asked.Concat(Texts.Where(t => t != null))!)
                foreach (var by in new[] { "none", "request-10", "request-12" })
                {
                    var others = all.Where(x => !string.IsNullOrWhiteSpace(asked) && x.BTCTxHash!.Trim().ToLowerInvariant() == asked!.Trim().ToLowerInvariant() && x.TransactionHash != by).Select(x => x.TransactionHash).ToList();
                    Assert.Equal(others.Count > 0, CompletedWithdrawalConfirmation.IsBtcTxidAlreadyUsed(asked, by, out var usedBy));
                    if (others.Count > 0) Assert.Contains(usedBy, others); else Assert.Null(usedBy);
                    if (others.Count > 0) found++;
                }
            Assert.True(found > 60, $"{found}");
        }

        /// <summary>Counted at the database: one transaction or a vault's two thousand, only the records that name them.</summary>
        [Fact]
        public void ALookUp_ReadsOnlyTheRecordsThatNameItsTransactions()
        {
            BridgeBurnLookupTests.FillThePast(500);
            var rows = VBTCWithdrawalRequest.GetVBTCWithdrawalRequestDb()!;
            rows.InsertBulk(Enumerable.Range(0, 500).Select(i => new VBTCWithdrawalRequest { RequestorAddress = "xA", OriginalUniqueId = "u" + i, SmartContractUID = "v:1", TransactionHash = "request-" + i, IsCompleted = i % 5 != 0, BTCTxHash = Txid(5_000 + i) }));
            // As many ids as a completion may name, in their longest form: keyed one by one like any other.
            VBTCBridgeBtcExitState.TryInsert(new VBTCBridgeBtcExitState { BaseBurnTxHash = "0x" + Txid(9), BtcTxHash = string.Join(", ", Enumerable.Range(9_000, 200).Select(i => "0x" + Txid(i))) });
            rows.InsertBulk(Enumerable.Range(0, 100).Select(i => new VBTCWithdrawalRequest { RequestorAddress = "xB", OriginalUniqueId = "s" + i, SmartContractUID = "v:1", TransactionHash = "same-" + i, IsCompleted = true, BTCTxHash = Txid(8_000) }));
            for (var i = 0; i < 3; i++) VBTCBridgeBtcExitState.TryInsert(new VBTCBridgeBtcExitState { BaseBurnTxHash = "0x" + Txid(i), BtcTxHash = Txid(10 * i) + "," + Txid(10 * i + 1) });
            var reads = BridgeStoreReads.Open(DbContext.RSRV_VBTC_WITHDRAWAL_REQUESTS);

            foreach (var (asked, records) in new (string[] Asked, int Records)[]
                     { (new[] { Txid(10) }, 1), (new[] { Txid(77) }, 0), (Enumerable.Range(0, 2_000).Select(Txid).ToArray(), 3), (Array.Empty<string>(), 0), (new[] { "", " " }, 0) })
            {
                var read = reads.During(() => CompletedWithdrawalConfirmation.BridgeExitTxIds(asked));
                Assert.Empty(BridgeStoreReads.Full(read));
                Assert.Equal(records, read.Sum(r => r.Records));
                Assert.Equal(asked.Any(a => a.Trim().Length > 0), read.Count > 0);
            }
            var used = reads.During(() => Assert.True(CompletedWithdrawalConfirmation.IsBtcTxidAlreadyUsed(Txid(5_001), "another", out _)));
            Assert.Empty(BridgeStoreReads.Full(used));
            Assert.Equal(1, used.Sum(r => r.Records));
            // Named by many: its own and the first other settle it.
            used = reads.During(() => Assert.True(CompletedWithdrawalConfirmation.IsBtcTxidAlreadyUsed(Txid(8_000), "same-0", out _)));
            Assert.True(used.Sum(r => r.Records) <= 2, string.Join(Environment.NewLine, used));
        }
    }
}
