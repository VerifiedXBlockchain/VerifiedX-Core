using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using LiteDB;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Models.SmartContracts;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Stores every node reads in block validation and apply are indexed on the fields they are looked up by, so a lookup
    /// does not read every row ever stored; readers keep the order rows were read in before (fifth review, round 33).
    /// </summary>
    [Collection("DbContextSequential")]
    public partial class VbtcStoreIndexTests : IDisposable
    {
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath;

        public VbtcStoreIndexTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"vsi_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            _priorCustomPath = Globals.CustomPath;
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
        }

        public void Dispose()
        {
            try { DbContext.CloseDB(); } catch { }
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private static string[] IndexedFields(LiteDatabase db, string collection) =>
            db.GetCollection("$indexes").Find(Query.EQ("collection", collection)).Select(d => d["expression"].AsString).ToArray();

        /// <summary>
        /// Free text a transaction names is not indexed: LiteDB refuses an index key over 1,023 bytes and the write is lost
        /// where the index exists (round 34). Indexes an earlier build made on such fields are dropped at start.
        /// </summary>
        [Fact]
        public void FreeTextFields_AreNotIndexed_AndALongValueIsWritten()
        {
            DbContext.DB_SmartContractStateTrei.GetCollection<SmartContractStateTrei>(DbContext.RSRV_SCSTATE_TREI).EnsureIndex(x => x.OwnerAddress);
            DbContext.DB_SmartContractStateTrei.GetCollection<SmartContractStateTrei>(DbContext.RSRV_SCSTATE_TREI).EnsureIndex(x => x.TokenDetails.ContractOwner);
            DbContext.DB_Wallet.GetCollection<TokenVote>(DbContext.RSRV_TOKEN_VOTE).EnsureIndex(x => x.TopicUID);
            DbContext.CloseDB();
            DbContext.Initialize();                                                              // a node that ran round 33
            var contractFields = IndexedFields(DbContext.DB_SmartContractStateTrei, DbContext.RSRV_SCSTATE_TREI);
            Assert.DoesNotContain("$.OwnerAddress", contractFields);
            Assert.DoesNotContain("$.TokenDetails.ContractOwner", contractFields);
            var voteFields = IndexedFields(DbContext.DB_Wallet, DbContext.RSRV_TOKEN_VOTE);
            Assert.DoesNotContain("$.TopicUID", voteFields);
            Assert.Contains("$.Address", voteFields);

            var longText = new string('A', 1100);
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei { SmartContractUID = "long-owner", OwnerAddress = "xA", TokenDetails = new TokenDetails { ContractOwner = "xA" } });
            var contract = SmartContractStateTrei.GetSmartContractState("long-owner")!;
            contract.OwnerAddress = longText; contract.TokenDetails!.ContractOwner = longText;
            SmartContractStateTrei.UpdateSmartContract(contract);
            Assert.Equal(longText, SmartContractStateTrei.GetSmartContractState("long-owner")!.OwnerAddress);
            DbContext.DB_Wallet.GetCollection<TokenVote>(DbContext.RSRV_TOKEN_VOTE).Insert(new TokenVote { TopicUID = longText, Address = "xA", SmartContractUID = "long-owner" });
            Assert.Equal(1, DbContext.DB_Wallet.GetCollection<TokenVote>(DbContext.RSRV_TOKEN_VOTE).Count());
        }

        /// <summary>Settlement reads the pending rows that are due, and only those, through an index (round 34).</summary>
        [Fact]
        public void ReserveRows_DueToSettle_AreTheOldQuerysRows()
        {
            var col = ReserveTransactions.GetReserveTransactionsDb()!;
            var statuses = new[] { ReserveTransactionStatus.Pending, ReserveTransactionStatus.Confirmed, ReserveTransactionStatus.CalledBack, ReserveTransactionStatus.Pending };
            for (var i = 0; i < 40; i++)
                col.Insert(new ReserveTransactions { Id = Guid.NewGuid(), Hash = "h" + i, ConfirmTimestamp = 1_000 + i * 10, ReserveTransactionStatus = statuses[i % statuses.Length] });
            col.Insert(new ReserveTransactions { Id = Guid.NewGuid(), Hash = "far", ConfirmTimestamp = long.MaxValue - 5, ReserveTransactionStatus = ReserveTransactionStatus.Pending });
            Assert.Contains(ReserveTransactions.DueIndexName, DbContext.DB_Reserve.GetCollection("$indexes").Find(Query.EQ("collection", DbContext.RSRV_RESERVE_TRANSACTIONS)).Select(d => d["name"].AsString));
            foreach (var before in new[] { 0L, 1_000L, 1_001L, 1_155L, 1_400L, long.MaxValue })
            {
                var old = col.Query().Where(x => x.ConfirmTimestamp < before && x.ReserveTransactionStatus == ReserveTransactionStatus.Pending).ToList().Select(x => x.Hash).OrderBy(h => h).ToList();
                Assert.Equal(old, ReserveTransactions.DueRows(col, before).Select(x => x.Hash).OrderBy(h => h).ToList());
            }
            Assert.Equal(10, ReserveTransactions.DueRows(col, 1_200).Count);       // 1,000..1,190: the 20 rows, half pending
            var plan = string.Join(" ", DbContext.DB_Reserve.Execute($"EXPLAIN SELECT $ FROM {DbContext.RSRV_RESERVE_TRANSACTIONS} WHERE {ReserveTransactions.DueIndexExpression} < 1200").ToEnumerable().Select(d => d.ToString()));
            Assert.Contains(ReserveTransactions.DueIndexName, plan);

            // Of the rows due, those that hand a vault over after a recovery, through an index of their own.
            foreach (var (n, status) in new[] { (1, ReserveTransactionStatus.Pending), (2, ReserveTransactionStatus.Confirmed), (3, ReserveTransactionStatus.Pending) })
                col.Insert(new ReserveTransactions { Id = Guid.NewGuid(), Hash = StateData.HandoverHash + n, ConfirmTimestamp = 1_000 * n, ReserveTransactionStatus = status });
            Assert.Equal(StateData.HandoverHash + 1, Assert.Single(ReserveTransactions.HandoversDue(col, 3_000)).Hash);
            Assert.Equal(2, ReserveTransactions.HandoversDue(col, 3_001).Count);
            plan = string.Join(" ", DbContext.DB_Reserve.Execute($"EXPLAIN SELECT $ FROM {DbContext.RSRV_RESERVE_TRANSACTIONS} WHERE {ReserveTransactions.HandoverIndexExpression} < 1200").ToEnumerable().Select(d => d.ToString()));
            Assert.Contains(ReserveTransactions.HandoverIndexName, plan);
        }

        [Fact]
        public async Task PendingVaultTransfers_AreReadOncePerReserveInABlockUntilTheStoreChanges()
        {
            var rows = ReserveTransactions.GetReserveTransactionsDb()!;
            ReserveTransactions Add(string sender, string hash)
            {
                var row = new ReserveTransactions
                {
                    Id = Guid.NewGuid(), Hash = hash, FromAddress = sender, TransactionType = TransactionType.VBTC_V2_TRANSFER,
                    ReserveTransactionStatus = ReserveTransactionStatus.Pending, Data = "{\"Amount\":1.25,\"ContractUID\":\"vault\"}"
                };
                rows.Insert(row);
                return row;
            }
            decimal Total(string who = "a", string? except = null) =>
                ReserveTransactions.GetPendingVBTCTransferTotal(who, "vault", except);
            Add("a", "one");
            var second = Add("a", "two");
            Add("b", "three");
            using (new ReserveTransactions.BlockReads())
            {
                var start = TextReads.AskedForTests;
                Assert.Equal(2.5m, Total());
                await Task.Yield();
                Assert.Equal(1.25m, Total(except: "one"));
                Assert.Equal(1.25m, Total("b"));
                Assert.Equal(0m, Total("b", "three"));
                Assert.Equal(3, TextReads.AskedForTests - start);

                second.ReserveTransactionStatus = ReserveTransactionStatus.Confirmed;
                Assert.True(rows.Update(second));
                Assert.Equal(1.25m, Total());
                Assert.True(DbContext.DB_Reserve.BeginTrans());
                try
                {
                    Add("a", "four");
                    Assert.Equal(2.5m, Total());
                }
                finally { Assert.True(DbContext.DB_Reserve.Rollback()); }
                Assert.Equal(1.25m, Total());
                Assert.True(rows.Delete(second.Id));
                var afterDelete = TextReads.AskedForTests;
                Assert.Equal(1.25m, Total());
                Assert.Equal(1, TextReads.AskedForTests - afterDelete);

                Assert.Equal(0m, Total("c"));
                Assert.True(DbContext.DB_Reserve.BeginTrans());
                try
                {
                    Add("c", "five");
                    Assert.True(DbContext.DB_Reserve.Commit());
                }
                catch
                {
                    DbContext.DB_Reserve.Rollback();
                    throw;
                }
                Assert.Equal(1.25m, Total("c"));
            }
            var outside = TextReads.AskedForTests;
            Assert.Equal(1.25m, Total());
            using (new ReserveTransactions.BlockReads()) Assert.Equal(1.25m, Total());
            Assert.Equal(2, TextReads.AskedForTests - outside);
        }

        [Fact]
        public void PendingVaultTransfers_UseOnlyTheWaitingRowsOfTheSender()
        {
            var col = ReserveTransactions.GetReserveTransactionsDb()!;
            const string sender = "reserve";
            const string index = ReserveTransactions.PendingTransferIndexName;
            void Add(string hash, string from, TransactionType type, ReserveTransactionStatus status) =>
                col.Insert(new ReserveTransactions
                {
                    Id = Guid.NewGuid(), Hash = hash, FromAddress = from, TransactionType = type,
                    ReserveTransactionStatus = status, Data = "{\"Amount\":1.25,\"ContractUID\":\"vault\"}"
                });
            for (int i = 0; i < 100; i++)
            {
                Add("payment" + i, sender, TransactionType.TX, ReserveTransactionStatus.Pending);
                Add("settled" + i, sender, TransactionType.VBTC_V2_TRANSFER, ReserveTransactionStatus.Confirmed);
            }
            Add("other", "another", TransactionType.VBTC_V2_TRANSFER, ReserveTransactionStatus.Pending);
            Add("one", sender, TransactionType.VBTC_V2_TRANSFER, ReserveTransactionStatus.Pending);
            Add("two", "RESERVE", TransactionType.VBTC_V2_TRANSFER, ReserveTransactionStatus.Pending);
            void Check()
            {
                var old = col.Query().Where(x => x.FromAddress == sender && x.TransactionType == TransactionType.VBTC_V2_TRANSFER
                    && x.ReserveTransactionStatus == ReserveTransactionStatus.Pending).ToList();
                Assert.Equal(old.Select(x => x.Hash).OrderBy(h => h),
                    ReserveTransactions.PendingVBTCTransfers(sender).Select(x => x.Hash).OrderBy(h => h));
                Assert.Equal(1.25m * old.Count(x => x.Hash != "one"),
                    ReserveTransactions.GetPendingVBTCTransferTotal(sender, "vault", "one"));
            }
            Check();
            var predicate = ReserveTransactions.PendingTransfersFrom(sender);
            Assert.Equal(index, col.Query().Where(predicate).GetPlan()["index"]["name"].AsString);
            Assert.Equal(2, col.Find(predicate).Count());
            var row = col.FindOne(x => x.Hash == "one");
            row.ReserveTransactionStatus = ReserveTransactionStatus.CalledBack;
            col.Update(row);
            Check();
            Assert.True(col.DropIndex(index));
            Check();
        }

        /// <summary>Cancellations are indexed (UID; request hash up to 200 characters) and found as the database compares (round 35).</summary>
        [Fact]
        public void Cancellations_AreIndexed_AndFoundAsTheCollationMatches()
        {
            var col = VBTCWithdrawalCancellation.GetDb();
            var fields = IndexedFields(DbContext.DB_vBTC, DbContext.RSRV_VBTC_V2_CANCELLATIONS);
            Assert.Contains("$.CancellationUID", fields);
            Assert.DoesNotContain("$.WithdrawalRequestHash", fields);
            var padded = "abcd" + new string('\u200B', 1100);
            col.Insert(new VBTCWithdrawalCancellation { CancellationUID = "CANCEL_1", WithdrawalRequestHash = "ABCD", SmartContractUID = "v" });
            col.Insert(new VBTCWithdrawalCancellation { CancellationUID = "CANCEL_2", WithdrawalRequestHash = "other", SmartContractUID = "v" });
            col.Insert(new VBTCWithdrawalCancellation { CancellationUID = "CANCEL_3", WithdrawalRequestHash = padded, SmartContractUID = "v" });
            col.Insert(new VBTCWithdrawalCancellation { CancellationUID = "CANCEL_4", WithdrawalRequestHash = "abcd", SmartContractUID = "v" });
            Assert.Equal(4, col.Count());
            List<string> Scan(string h) => col.Query().ToList().OrderBy(x => x.Id)
                .Where(x => x.WithdrawalRequestHash != null && DbContext.DB_vBTC.Collation.Compare(x.WithdrawalRequestHash, h) == 0)
                .Select(x => x.CancellationUID).ToList();
            foreach (var h in new[] { "abcd", "ABCD", "other", "none", padded })
                Assert.Equal(Scan(h), VBTCWithdrawalCancellation.RowsForRequest(col, h).Select(x => x.CancellationUID).ToList());
        }

        [Fact]
        public void TheMempool_IsIndexedWhereItLives()
        {
            var fields = IndexedFields(DbContext.DB_Mempool, DbContext.RSRV_TRANSACTION_POOL);
            Assert.Contains("$.Hash", fields);
            Assert.Contains("$.FromAddress", fields);
            Assert.Contains("$.TransactionType", fields);
            Assert.Equal(DbContext.RSRV_TRANSACTION_POOL, TransactionData.GetPool().Name);
            var plan = string.Join(" ", DbContext.DB_Mempool.Execute($"EXPLAIN SELECT $ FROM {DbContext.RSRV_TRANSACTION_POOL} WHERE $.Hash = 'h'").ToEnumerable().Select(d => d.ToString()));
            Assert.Contains("INDEX SEEK", plan);
        }

        [Fact]
        public void WalletTransactions_AreIndexedByStatus() =>
            Assert.Contains("$.TransactionStatus", IndexedFields(DbContext.DB_Wallet, DbContext.RSRV_TRANSACTIONS));

        [Fact]
        public void BridgeLocks_AreNotIndexedByVault_AndStillFoundByIt()
        {
            var col = VBTCBridgeLockState.GetCollection();
            Assert.DoesNotContain("$.SmartContractUID", IndexedFields(DbContext.DB_VBTCWithdrawalRequests, VBTCBridgeLockState.CollectionName));
            col.Insert(new VBTCBridgeLockState { LockId = "a", SmartContractUID = "vault", OwnerAddress = "xA" });
            col.Insert(new VBTCBridgeLockState { LockId = "b", SmartContractUID = "other", OwnerAddress = "xB" });
            Assert.Equal(new[] { "xA" }, VerifiedXCore.Bitcoin.Attestation.BtcVaultLedger.OpenClaimants("vault").ToArray());
        }

        /// <summary>
        /// A request's contract UID is indexed only up to 200 characters: a longer one is written (a plain index lost the
        /// write) and still found; a contract's rows are those the collation matches, in the scan's order (round 34).
        /// </summary>
        [Fact]
        public void WithdrawalRequests_ByContract_AreTheRowsTheCollationMatches_LongOnesIncluded()
        {
            var col = VBTCWithdrawalRequest.GetVBTCWithdrawalRequestDb()!;
            var padded = "vault" + new string('\u200B', 1100);
            col.Insert(new VBTCWithdrawalRequest { TransactionHash = "t1", SmartContractUID = "VAULT", RequestorAddress = "x1" });
            col.Insert(new VBTCWithdrawalRequest { TransactionHash = "t2", SmartContractUID = "other", RequestorAddress = "x2" });
            col.Insert(new VBTCWithdrawalRequest { TransactionHash = "t3", SmartContractUID = new string('v', 1100), RequestorAddress = "x3" });
            col.Insert(new VBTCWithdrawalRequest { TransactionHash = "t4", SmartContractUID = "vault", RequestorAddress = "x4" });
            col.Insert(new VBTCWithdrawalRequest { TransactionHash = "t5", SmartContractUID = null, RequestorAddress = "x5" });
            Assert.Equal(5, col.Count());                                          // the 1,100-character UID was written

            List<string> Scan(string uid) => col.Query().ToList().OrderBy(x => x.Id)
                .Where(x => x.SmartContractUID != null && DbContext.DB_VBTCWithdrawalRequests.Collation.Compare(x.SmartContractUID, uid) == 0)
                .Select(x => x.TransactionHash).ToList();
            foreach (var uid in new[] { "vault", "Vault", "other", new string('v', 1100), new string('V', 1100), "none", padded })
                Assert.Equal(Scan(uid), VBTCWithdrawalRequest.RowsOfContract(col, uid).Select(x => x.TransactionHash).ToList());
            Assert.Equal(new[] { "t1", "t4" }, VBTCWithdrawalRequest.RowsOfContract(col, "vault").Select(x => x.TransactionHash).ToArray());
        }

        [Fact]
        public void WithdrawalRequests_AreIndexed_AndTheFirstOfSeveralIsStillTheEarliestRow()
        {
            var fields = IndexedFields(DbContext.DB_VBTCWithdrawalRequests, DbContext.RSRV_VBTC_WITHDRAWAL_REQUESTS);
            Assert.Contains("$.TransactionHash", fields);
            Assert.DoesNotContain("$.SmartContractUID", fields);                   // unbounded before the path-audit rules (round 34)
            Assert.Contains("$.RequestorAddress", fields);

            var col = VBTCWithdrawalRequest.GetVBTCWithdrawalRequestDb()!;
            col.Insert(new VBTCWithdrawalRequest { TransactionHash = "req", SmartContractUID = "vault", RequestorAddress = "xA", Amount = 1M });
            col.Insert(new VBTCWithdrawalRequest { TransactionHash = "req", SmartContractUID = "vault", RequestorAddress = "xB", Amount = 2M });
            var first = col.Query().ToList().OrderBy(x => x.Id).First();
            first.TransactionHash = "moved"; col.Update(first);             // its index entry moves behind the other's
            first.TransactionHash = "req"; col.Update(first);
            Assert.Equal("xA", VBTCWithdrawalRequest.GetByTransactionHash("req", "vault")!.RequestorAddress);
            Assert.Equal("xA", VBTCWithdrawalRequest.GetByTransactionHash("req")!.RequestorAddress);
        }

        /// <summary>
        /// The holder limit's count of a vault's open claimants (BtcVaultLedger.OpenClaimants) read every withdrawal row and
        /// every bridge lock the vault ever had; both are kept for good, so a transfer's validation grew with the vault's
        /// history. It now reads only open rows through indexes, and finds the same claimants as the old query.
        /// </summary>
        [Fact]
        public void OpenClaimants_ReadThroughIndexes_AreTheOldQuerysClaimants()
        {
            const string vault = "abcdef0123456789abcdef0123456789:1790000000";
            var rows = DbContext.DB_BtcAttest.GetCollection<VerifiedXCore.Bitcoin.Attestation.VaultWithdrawalRow>(VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.Withdrawals);
            var states = Enum.GetValues<VerifiedXCore.Bitcoin.Attestation.VaultWithdrawalState>();
            var n = 0;
            foreach (var uid in new[] { vault, vault.ToUpperInvariant(), "other:1790000000" })
                foreach (var state in states)
                    foreach (var (sweep, exit, owed, returned) in new[] { (false, false, 0L, 0L), (false, false, 500L, 0L), (false, false, 500L, 7L), (true, false, 0L, 0L), (false, true, 0L, 0L) })
                    {
                        n++;
                        rows.Insert(new VerifiedXCore.Bitcoin.Attestation.VaultWithdrawalRow
                        {
                            Ref = "r" + n, SmartContractUID = uid, State = state, Requester = "xRequester" + n, IsSweep = sweep, IsBridgeExit = exit,
                            ShareReturnSats = owed, ShareReturnedAtVfxHeight = returned, ShareReturnDueBitcoinHeight = owed > 0 && returned == 0 ? 900 : 0,
                        });
                    }
            var locks = VBTCBridgeLockState.GetCollection();
            // A UID too long for the index that the collation still takes for the vault's (padded with characters it passes over).
            var padded = vault + new string('​', 200);
            Assert.True(padded.Length > 200);
            foreach (var uid in new[] { vault, vault.ToUpperInvariant(), "other:1790000000", padded, new string('z', 250) })
                foreach (var (unlocked, blacklisted) in new[] { (false, false), (true, false), (false, true), (true, true) })
                {
                    n++;
                    locks.Insert(new VBTCBridgeLockState { LockId = "l" + n, SmartContractUID = uid, OwnerAddress = "xLocker" + n, IsUnlocked = unlocked, IsBlacklisted = blacklisted });
                }

            // The old query, word for word.
            var expected = new HashSet<string>(StringComparer.Ordinal);
            foreach (var row in rows.Find(x => x.SmartContractUID == vault))
                if ((row.State == VerifiedXCore.Bitcoin.Attestation.VaultWithdrawalState.Waiting || row.State == VerifiedXCore.Bitcoin.Attestation.VaultWithdrawalState.Pinned
                        || row.State == VerifiedXCore.Bitcoin.Attestation.VaultWithdrawalState.Held
                        || (row.State == VerifiedXCore.Bitcoin.Attestation.VaultWithdrawalState.Settled && row.ShareReturnSats > 0 && row.ShareReturnedAtVfxHeight == 0))
                    && !row.IsSweep && !row.IsBridgeExit && !string.IsNullOrEmpty(row.Requester))
                    expected.Add(row.Requester);
            foreach (var bridgeLock in locks.Find(x => x.SmartContractUID == vault))
                if (!bridgeLock.IsUnlocked && !bridgeLock.IsBlacklisted && !string.IsNullOrEmpty(bridgeLock.OwnerAddress))
                    expected.Add(bridgeLock.OwnerAddress);

            Assert.True(expected.Count >= 6, $"the old query found {expected.Count}");
            Assert.Contains(locks.Find(x => x.SmartContractUID == vault), l => l.SmartContractUID == padded && !l.IsUnlocked && !l.IsBlacklisted); // the old query counted it
            Assert.Equal(expected.OrderBy(a => a, StringComparer.Ordinal), VerifiedXCore.Bitcoin.Attestation.BtcVaultLedger.OpenClaimants(vault).OrderBy(a => a, StringComparer.Ordinal));
            Assert.Contains(VBTCBridgeLockState.OpenLockIndexName, DbContext.DB_VBTCWithdrawalRequests.GetCollection("$indexes")
                .Find(Query.EQ("collection", VBTCBridgeLockState.CollectionName)).Select(d => d["name"].AsString));
        }
    }
}
