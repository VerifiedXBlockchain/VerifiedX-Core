using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A block's transactions leave the mempool in groups, so that a full block does not leave more waiting for the disk than the
    /// mempool may have: it would refuse what comes meanwhile, on a node with nothing wrong.
    /// </summary>
    [Collection("DbContextSequential")]
    public class MinedTransactionsLeaveMempoolTests : MembershipChainTestBase
    {
        private readonly V _receiver = NewKey();
        private readonly List<int> _deletes = new();

        public MinedTransactionsLeaveMempoolTests()
        {
            NodeShutdown.ResetForTests();
            TransactionData.DeletingMinedForTests = hashes => _deletes.Add(hashes.Count);
        }

        public override void Dispose()
        {
            TransactionData.DeletingMinedForTests = null;
            foreach (var key in Globals.MempoolNullifiers.Keys.Where(k => k.StartsWith("claim-"))) Globals.MempoolNullifiers.TryRemove(key, out _);
            base.Dispose();
        }

        private VfxTx Transfer(long nonce)
        {
            var sender = Casters[0];
            var tx = new VfxTx
            {
                Timestamp = TimeUtil.GetTime(), FromAddress = sender.Address, ToAddress = _receiver.Address, Amount = 0.0001M, Fee = 0, Nonce = nonce,
                TransactionType = TransactionType.TX, Data = "[\"memo\"]", TransactionRating = TransactionRating.A,
            };
            tx.Fee = FeeCalcService.CalculateTXFee(tx);
            tx.Build();
            tx.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(tx.Hash, sender.Key, sender.Pub);
            return tx;
        }

        private static LiteDB.ILiteCollection<VfxTx> Pool => TransactionData.GetPool();
        private static List<string> Pooled() => Pool.FindAll().Select(x => x.Hash).OrderBy(x => x, StringComparer.Ordinal).ToList();
        private static List<string> Hashes(IEnumerable<VfxTx> txs) => txs.Select(x => x.Hash).OrderBy(x => x, StringComparer.Ordinal).ToList();
        private static void Claim(VfxTx tx) => Globals.MempoolNullifiers["claim-" + tx.Hash] = tx.Hash;
        private static bool Claimed(VfxTx tx) => Globals.MempoolNullifiers.ContainsKey("claim-" + tx.Hash);
        private static void Admit(VfxTx tx) => Assert.True(MempoolEvictionUtility.TryAdmitAndInsert(tx, Pool, out var reason), reason);
        private static VfxTx Row(int i) => new() { Hash = $"row-{i}", FromAddress = $"R{i}", ToAddress = "R", Timestamp = 1, Amount = 1M, Fee = 0.001M };

        /// <summary>
        /// The disk writes nothing while a full block is applied, so all its writes are counted: they stay within what may wait, no
        /// transaction that comes meanwhile is refused, and what is not in the block stays in the mempool, with its claims.
        /// </summary>
        [Fact]
        public async Task AFullBlocksTransactions_Leave_InAFewCommits_AndTheMempoolGoesOnTakingOthers()
        {
            await Start();
            StateTreiStatusService.SetSynced(Tip);
            var mined = Enumerable.Range(0, Globals.MaxTransactionsPerBlock - 1).AsParallel().AsOrdered().Select(i => Transfer(i)).ToList();
            var stays = Row(1);
            Pool.InsertSafe(mined.Append(stays));
            foreach (var tx in mined.Append(stays)) Claim(tx);
            MempoolEvictionUtility.InvalidateAdmissionStats();
            var arrivals = Enumerable.Range(0, 100).Select(i => { var tx = Row(1_000 + i); tx.TransactionRating = TransactionRating.A; return tx; }).ToList();
            var block = Relayed(NextBlock(null, null, mined.ToArray()));
            Assert.Null(StoreCheckpoint.OnDisk(DbContext.DB_Mempool, TimeSpan.FromSeconds(60)));

            var release = StoreCheckpointTests.HoldTheLogWriter(DbContext.DB_Mempool);
            try
            {
                var applying = Task.Run(() => BlockValidatorService.ValidateBlock(block, false));
                foreach (var tx in arrivals.Take(50)) Admit(tx);                        // beside the block
                Assert.True(await applying);
                foreach (var tx in arrivals.Skip(50)) Admit(tx);                        // and right after it
                var waiting = StoreCheckpointTests.WaitingPages(DbContext.DB_Mempool);
                Assert.InRange(waiting, 1, StoreCheckpoint.MostWaiting / 2);
                Assert.False(StoreCheckpoint.IsFarBehind(DbContext.DB_Mempool));
            }
            finally { release(); }
            Assert.Equal(Hashes(arrivals.Append(stays)), Pooled());
            Assert.All(mined, tx => Assert.False(Claimed(tx)));
            Assert.True(Claimed(stays));
            Assert.Equal(6, _deletes.Count);                                            // 2,999 in groups of 500
        }

        /// <summary>Some of a block's transactions were never in this node's mempool: only those that were are deleted, and only their claims go.</summary>
        [Fact]
        public async Task ABlockWithTransactionsThatWereNotPooled_TakesOutThoseThatWere_WithTheirClaims()
        {
            await Start();
            StateTreiStatusService.SetSynced(Tip);
            var mined = Enumerable.Range(0, 4).Select(i => Transfer(i)).ToList();
            var others = new[] { Row(1), Row(2) };
            Pool.InsertSafe(others.Append(mined[1]).Append(mined[3]));
            foreach (var tx in mined.Concat(others)) Claim(tx);

            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null, mined.ToArray())), false));
            Assert.Equal(Hashes(others), Pooled());
            Assert.Equal(new[] { 2 }, _deletes);
            Assert.Equal(new[] { true, false, true, false }, mined.Select(Claimed));
            Assert.All(others, tx => Assert.True(Claimed(tx)));

            _deletes.Clear();
            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null, Transfer(4))), false));
            Assert.Empty(_deletes);                                                     // none of its transactions was in the mempool: nothing is written
        }

        /// <summary>
        /// A group that fails is tried again row by row: one that cannot be deleted stays alone, and is logged. The same where the
        /// store fails after it has deleted some of the group: none of them is taken for gone.
        /// </summary>
        [Fact]
        public async Task AGroupThatFails_IsTriedAgainOneByOne_AndWhatStaysIsLogged()
        {
            await Start();
            var mined = Enumerable.Range(0, 1_200).Select(Row).ToList();
            var bad = mined[700].Hash;
            Pool.InsertSafe(mined);
            foreach (var tx in mined.Skip(698).Take(4)) Claim(tx);
            TransactionData.DeletingMinedForTests = hashes =>
            {
                _deletes.Add(hashes.Count);
                if (!hashes.Contains(bad)) return;
                if (hashes.Count > 1) Pool.DeleteMany(TransactionData.HashIn(hashes.TakeWhile(hash => hash != bad)));
                throw new IOException("the row cannot be written");
            };

            using var failures = new DbExtensions.FailureScope(DbContext.RSRV_TRANSACTION_POOL);
            Assert.Equal(1, TransactionData.RemoveMined(Pool, mined));
            Assert.Equal(2, failures.Count);                                            // the group, and the row by itself
            Assert.Equal(new[] { bad }, Pooled());
            Assert.Equal(500, _deletes.Count(count => count == 1));                     // the second group alone
            Assert.Equal(new[] { 500, 500, 200 }, _deletes.Where(count => count > 1));
            Assert.All(mined.Skip(698).Take(4), tx => Assert.False(Claimed(tx)));
            var log = string.Concat(Directory.EnumerateFiles(Globals.CustomPath!, "errorlog.txt", SearchOption.AllDirectories).Select(File.ReadAllText));
            Assert.Contains($"1 transaction(s) of a block could not be taken out of the mempool: {bad}", log);
        }

        /// <summary>The rows of a group are found by the index on their hashes, not by reading the mempool.</summary>
        [Fact]
        public async Task AGroupIsFoundByTheHashIndex()
        {
            await Start();
            Pool.InsertSafe(Enumerable.Range(0, 50).Select(Row));
            var plan = Pool.Query().Where(TransactionData.HashIn(new[] { "row-1", "row-2" })).PlanOf();
            Assert.Equal("Hash", plan["index"]["name"].AsString);
            Assert.Contains("SEEK", plan["index"]["mode"].AsString);
        }
    }
}
