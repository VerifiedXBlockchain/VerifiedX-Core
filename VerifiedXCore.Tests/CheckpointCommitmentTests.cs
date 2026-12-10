using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using LiteDB;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The state commitment at each finality checkpoint (trust model item 10): computed as the block after a checkpoint
    /// starts, over the rows written since the checkpoint before, chained to its commitment, in one canonical form. Blocks
    /// are applied with StateData.UpdateTreis. Checkpoints every 10 blocks from block 600.
    /// </summary>
    [Collection("DbContextSequential")]
    public class CheckpointCommitmentTests : IDisposable
    {
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly Block _priorLastBlock = Globals.LastBlock;
        private readonly long _priorVote = Globals.FinalityVoteHeight;
        private readonly long _priorEpoch = Globals.FinalityEpochBlocks;
        private readonly long _priorBond = Globals.ValidatorBondHeight;
        private readonly long _priorRecord = Globals.BitcoinAttestationRecordHeight;

        public CheckpointCommitmentTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"fncommit_test_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
            Globals.ValidatorBondHeight = long.MaxValue;
            Globals.BitcoinAttestationRecordHeight = long.MaxValue;
            Globals.FinalityVoteHeight = 600;
            Globals.FinalityEpochBlocks = 10;
            Globals.LastBlock = new Block { Height = 599 };
        }

        public void Dispose()
        {
            try { DbContext.CloseDB(); } catch { }
            Globals.LastBlock = _priorLastBlock;
            Globals.FinalityVoteHeight = _priorVote;
            Globals.FinalityEpochBlocks = _priorEpoch;
            Globals.ValidatorBondHeight = _priorBond;
            Globals.BitcoinAttestationRecordHeight = _priorRecord;
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private static async Task Apply(long height)
        {
            var block = new Block { Height = height, Hash = $"b{height}-{Guid.NewGuid():N}", StateRoot = "root" + height, Timestamp = 1_800_000_000L + height, Transactions = new List<Transaction>() };
            BlockchainData.GetBlocks().InsertSafe(block);
            Assert.True(await StateData.UpdateTreis(block));
            Globals.LastBlock = block;
        }

        /// <summary>An account written by the block at <paramref name="height"/>.</summary>
        private static void Write(string address, decimal balance, long height)
        {
            StateWriteContext.SetHeight(height);
            try
            {
                var col = StateData.GetAccountStateTrei();
                var row = col.FindOne(x => x.Key == address);
                if (row == null) col.InsertSafe(new AccountStateTrei { Key = address, Balance = balance, Nonce = 0 });
                else { row.Balance = balance; col.UpdateSafe(row); }
            }
            finally { StateWriteContext.Clear(); }
        }

        [Fact]
        public async Task ACheckpoint_IsCommittedAsTheNextBlockStarts_OverTheWholeState()
        {
            Write("xOld", 1M, 100);
            Write("xRecent", 2M, 605);
            await Apply(610);
            Assert.Null(CheckpointCommitment.At(610)); // not before the block after it
            var (expected, rows) = CheckpointCommitment.Compute(610, ""); // the state through 610, as 611 starts
            await Apply(611);

            var row = CheckpointCommitment.At(610)!;
            Assert.True(rows >= 2);
            Assert.Equal(rows, row.Rows);
            Assert.Equal(611, row.LastModifiedHeight);
            Assert.Equal(expected, row.Commitment);
            Assert.Equal(64, row.Commitment.Length);
        }

        /// <summary>
        /// A rollback writes back the rows it restores at its own height: the same state with other write heights commits
        /// to the same value, and a changed balance anywhere, however old the row, to another.
        /// </summary>
        [Fact]
        public void TheCommitment_DependsOnTheState_NotOnWhenARowWasWritten()
        {
            Write("xA", 1M, 100);
            Write("xB", 2M, 605);
            var (before, _) = CheckpointCommitment.Compute(610, "p");
            Write("xA", 1M, 607);
            Assert.Equal(before, CheckpointCommitment.Compute(610, "p").Commitment);
            Write("xA", 1.000M, 50);
            Assert.Equal(before, CheckpointCommitment.Compute(610, "p").Commitment);
            Write("xA", 1.01M, 50);
            Assert.NotEqual(before, CheckpointCommitment.Compute(610, "p").Commitment);
        }

        [Fact]
        public async Task EachCommitment_ChainsFromTheOneBefore_AndAnyWrittenValueChangesIt()
        {
            await Apply(601);   // checkpoint 600 is the gate's first: nothing before it
            Assert.True(string.IsNullOrEmpty(CheckpointCommitment.At(600)!.Previous));
            Write("xA", 1M, 605);
            await Apply(611);
            var first = CheckpointCommitment.At(610)!;
            Assert.Equal(CheckpointCommitment.At(600)!.Commitment, first.Previous);
            await Apply(621);
            Assert.Equal(first.Commitment, CheckpointCommitment.At(620)!.Previous);

            // The same window with another balance commits to something else.
            Assert.NotEqual(first.Commitment, CheckpointCommitment.Compute(610, "another").Commitment);
        }

        /// <summary>
        /// Accounts are numbered by the order a node inserted them: two nodes holding the same accounts inserted in another
        /// order commit to the same value.
        /// </summary>
        [Fact]
        public void TheCommitment_DoesNotDependOnTheOrderAccountsWereInserted()
        {
            Write("xA", 1M, 100);
            Write("xB", 2M, 101);
            var (first, _) = CheckpointCommitment.Compute(610, "p");
            var col = StateData.GetAccountStateTrei();
            foreach (var row in col.FindAll().ToList()) col.Delete(row.Id);
            Write("xB", 2M, 101);
            Write("xA", 1M, 100);
            Assert.NotEqual(1, StateData.GetAccountStateTrei().FindOne(x => x.Key == "xA")!.Id);
            Assert.Equal(first, CheckpointCommitment.Compute(610, "p").Commitment);
        }

        /// <summary>The checkpoint is committed before anything the next block changes, whatever its other block-start steps write.</summary>
        [Fact]
        public async Task TheCommitment_IsTakenBeforeTheNextBlocksOwnWrites()
        {
            await Apply(610);
            var (expected, _) = CheckpointCommitment.Compute(610, "");
            StateData.BlockStartStepForTests = h => { if (h == 611) Write("xWrittenAtTheStartOf611", 9M, 611); };
            try { await Apply(611); }
            finally { StateData.BlockStartStepForTests = null; }
            Assert.Equal(expected, CheckpointCommitment.At(610)!.Commitment);
        }

        [Fact]
        public async Task BelowTheGate_NothingIsCommitted()
        {
            Globals.FinalityVoteHeight = long.MaxValue;
            Write("xA", 1M, 605);
            await Apply(611);
            Assert.Null(CheckpointCommitment.At(610));
        }

        [Fact]
        public void TheCanonicalForm_IgnoresKeyOrder_TrailingZeros_AndIntegerWidth_AndLeavesOutTheWriteHeight()
        {
            var a = new BsonDocument { ["b"] = 1, ["a"] = new BsonValue(1.50M), ["LastModifiedHeight"] = 5L };
            var b = new BsonDocument { ["a"] = new BsonValue(1.5M), ["b"] = 1L, ["LastModifiedHeight"] = 9L };
            Assert.Equal(CheckpointCommitment.CanonicalRow(a), CheckpointCommitment.CanonicalRow(b));
            var c = new BsonDocument { ["a"] = new BsonValue(1.51M), ["b"] = 1 };
            Assert.NotEqual(CheckpointCommitment.CanonicalRow(a), CheckpointCommitment.CanonicalRow(c));
            // A string that looks like a number is not that number, and nested documents are sorted too.
            Assert.NotEqual(CheckpointCommitment.Canonical(new BsonValue("1")), CheckpointCommitment.Canonical(new BsonValue(1)));
            Assert.Equal(CheckpointCommitment.Canonical(new BsonDocument { ["y"] = 1, ["x"] = "q\"" }), CheckpointCommitment.Canonical(new BsonDocument { ["x"] = "q\"", ["y"] = 1L }));
        }

        [Fact]
        public async Task TheCommitments_AreInTheRollbackGuard_TheStateWipe_AndTheSnapshotSet_ButNotInTheirOwnCommitment()
        {
            await Apply(601);
            Assert.True(CheckpointCommitment.ChangedAbove(600));
            Assert.True(BtcAttestStore.ChangedAbove(600));
            Assert.Contains(CheckpointCommitment.Collection, BtcAttestStore.AllCollections);
            Assert.Contains(CheckpointCommitment.Collection, StateSnapshotService.SourceCollectionNames);
            Assert.DoesNotContain(StateSnapshotService.CommittedSources, s => s.Coll == CheckpointCommitment.Collection);
            Assert.Contains(StateSnapshotService.CommittedSources, s => s.Coll == DbContext.RSRV_ASTATE_TREI);
            // Only collections checked to hold nothing node-local: a withdrawal request's local signing state and the bridge
            // tables' local times are not chain state.
            Assert.Equal(new[] { "astate", "btccoin", "btchdr", "btcmeta", "btcpay", "btcscript", "btcsigners", "btctotal", "btcwd", "burnatt", "fnckpt", "fnvotes", "scstate", "valbond", "valevid", "valseat", "valseatset", "vledger" },
                StateSnapshotService.CommittedSources.Select(s => s.Tag).OrderBy(t => t, StringComparer.Ordinal));
        }
    }
}
