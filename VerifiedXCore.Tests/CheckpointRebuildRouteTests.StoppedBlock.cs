using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;
using VfxBlock = VerifiedXCore.Models.Block;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A node whose process ended between the steps of its last block (stored, applied to the state, the payments due at it settled):
    /// what the files held at that moment is what the next start opens. There is no snapshot to go back to.
    /// </summary>
    public partial class CheckpointRebuildRouteTests
    {
        private static string Files => GetPathUtility.GetDatabasePath();

        /// <summary>Copies the node's files as they are now to <paramref name="to"/>.</summary>
        private static void Copy(string from, string to)
        {
            Directory.CreateDirectory(to);
            foreach (var file in Directory.GetFiles(from))
            {
                // The process logger can still be writing after the stores close. Keep all database files and their journals.
                if (Path.GetFileName(file).Equals("errorlog.txt", StringComparison.OrdinalIgnoreCase)) continue;
                using var source = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var copy = File.Create(Path.Combine(to, Path.GetFileName(file)));
                source.CopyTo(copy);
            }
        }

        private static readonly string Kept = "stopped_at";
        private static string KeptFiles => Path.Combine(Path.GetDirectoryName(Files.TrimEnd(Path.DirectorySeparatorChar))!, Kept);

        private static void KeepFiles()
        {
            DbContext.CheckPoint().GetAwaiter().GetResult();
            Copy(Files, KeptFiles);
        }

        /// <summary>The process ended with the files as they were kept (or as they are), and the node starts again.</summary>
        private static async Task StartAgain(bool fromKept = true, Action? opened = null)
        {
            BlockApplyRecord.BeforeStepForTests = null;
            StateData.ApplyStepForTests = null;
            StateData.SettleRowForTests = null;
            StateData.NoteStateAppliedThrough(-1);
            if (!fromKept) KeepFiles();
            DbContext.CloseDB();
            Copy(KeptFiles, Files);
            DbContext.Initialize();
            opened?.Invoke();
            Globals.LastBlock = new VfxBlock { Height = -1 };
            Globals.MemBlocks.Clear();
            StartupService.SetBlockHeight();
            StartupService.SetLastBlock();
            await StartupService.FinishLastBlockAsync();
            CheckpointAccumulator.BuildAtStart();
        }

        /// <summary>A chain up to the block before <paramref name="last"/>, with no snapshot, and then that block, the files being kept at the moment asked for.</summary>
        private async Task KeepFilesDuring(long last, Action<Action> when)
        {
            await StartTheChain();
            await BlocksThrough(last - 1);
            StateSnapshotService.InvalidateAbove(-1);
            var kept = 0;
            when(() => { if (kept++ == 0) KeepFiles(); });
            await BlocksThrough(last);
            Assert.True(kept > 0, "the step was not reached");
        }

        [Theory]
        [InlineData(BlockApplyRecord.Step.Applying, DueAt)]     // stored, not applied; payments fall due at it
        [InlineData(BlockApplyRecord.Step.Applying, SentAt)]    // stored, not applied; no payment is due
        [InlineData(BlockApplyRecord.Step.Settling, DueAt)]     // applied, and its payments not settled
        [InlineData(BlockApplyRecord.Step.Applying, 110L, 110L)] // and at a checkpoint, whose commitment is of the state after both
        [InlineData(BlockApplyRecord.Step.Settling, 110L, 110L)]
        public async Task ABlockTheLastRunDidNotFinish_IsFinishedAtTheStart_AndTheStateIsThatOfANodeThatNeverStopped(object step, long last, long due = DueAt)
        {
            _dueAt = due;
            await KeepFilesDuring(last, keep => BlockApplyRecord.BeforeStepForTests = (s, h) => { if (h == last && s == (BlockApplyRecord.Step)step) keep(); });
            var rows = Rows();
            if (last == due) AssertSettled(rows);
            var later = await BlocksThrough(122);
            var (rowsLater, commitmentsLater) = (Rows(), Commitments(Tip));

            await StartAgain();

            Assert.Equal(last, Tip);
            AssertSame(rows, Rows());
            Assert.Equal(last, StateData.StateAppliedThrough);
            Assert.False(StateTreiStatusService.NeedsRepair());
            Assert.Equal(BlockApplyRecord.Tip.Done, BlockApplyRecord.Of(Globals.LastBlock));
            foreach (var block in later) await Take(block);
            AssertSame(rowsLater, Rows());
            Assert.Equal(commitmentsLater, Commitments(Tip));
        }

        /// <summary>
        /// The storage fails for a moment while the node starts, and what says how far the last block came can't be read. No block is taken
        /// over that one until it can, and it is finished then: by the start's check, or before the next block is judged.
        /// </summary>
        [Theory]
        [InlineData(BlockApplyRecord.Step.Applying, "the state's record", true)]
        [InlineData(BlockApplyRecord.Step.Applying, "the state's record", false)]
        [InlineData(BlockApplyRecord.Step.Settling, "the state's record", true)]
        [InlineData(BlockApplyRecord.Step.Settling, "the state's record", false)]
        [InlineData(BlockApplyRecord.Step.Applying, "the block's record", true)]
        [InlineData(BlockApplyRecord.Step.Applying, "the block's record", false)]
        [InlineData(BlockApplyRecord.Step.Settling, "the block's record", true)]
        [InlineData(BlockApplyRecord.Step.Settling, "the block's record", false)]
        public async Task ABlockLeftOpen_AsItsRecordCouldNotBeRead_IsFinishedOnceItReads(object step, string unread, bool byTheStartsCheck)
        {
            await KeepFilesDuring(DueAt, keep => BlockApplyRecord.BeforeStepForTests = (s, h) => { if (h == DueAt && s == (BlockApplyRecord.Step)step) keep(); });
            var rows = Rows();
            var later = await BlocksThrough(122);
            var (rowsLater, commitmentsLater) = (Rows(), Commitments(Tip));
            var (resyncing, readAgain) = (Globals.IsResyncing, StateTreiStatusService.ReadAgainMs);
            try
            {
                StateTreiStatusService.ReadAgainMs = 5;
                Action repair = () => { };
                await StartAgain(opened: () => repair = unread == "the state's record" ? ProbationWhileRunningTests.DamageTheRecord() : DamageTheRow());

                Assert.True(StartupService.LastBlockIsOpen);
                Assert.Equal(-1, StateData.StateAppliedThrough);
                Assert.False(await BlockValidatorService.ValidateBlock(Relayed(later[0]), false));
                Assert.Equal(DueAt, Tip);
                repair();
                if (byTheStartsCheck)
                {
                    Globals.IsResyncing = true; // the catch-up with peers is not run
                    await StartupService.DownloadBlocksOnStart();
                    Globals.IsResyncing = resyncing;
                    AssertSame(rows, Rows());
                    Assert.Equal(DueAt, StateData.StateAppliedThrough);
                    Assert.False(StartupService.LastBlockIsOpen);
                }
                foreach (var block in later) await Take(block);

                AssertSame(rowsLater, Rows());
                Assert.Equal(commitmentsLater, Commitments(Tip));
                Assert.False(StateTreiStatusService.NeedsRepair());
                Assert.Equal(BlockApplyRecord.Tip.Done, BlockApplyRecord.Of(Globals.LastBlock));
            }
            finally { (Globals.IsResyncing, StateTreiStatusService.ReadAgainMs) = (resyncing, readAgain); }
        }

        /// <summary>The record of the last block can't be read, until the action returned is run.</summary>
        private static Action DamageTheRow()
        {
            var rows = DbContext.DB_AccountStateTrei.GetCollection(BlockApplyRecord.Collection);
            var row = rows.FindById(1);
            var height = row["Height"];
            row["Height"] = "not a number";
            Assert.True(rows.Update(row));
            return () => { row["Height"] = height; Assert.True(rows.Update(row)); };
        }

        /// <summary>A block that has nothing left to finish holds none back, also while the state's record can't be read.</summary>
        [Fact]
        public async Task AFinishedBlock_HoldsNoneBack_WhileTheStatesRecordCannotBeRead()
        {
            await StartTheChain();
            await BlocksThrough(SentAt);
            KeepFiles();
            var next = Assert.Single(await BlocksThrough(SentAt + 1));
            Action repair = () => { };
            await StartAgain(opened: () => repair = ProbationWhileRunningTests.DamageTheRecord());
            Assert.False(StartupService.LastBlockIsOpen);
            await Take(next);
            repair();
        }

        /// <summary>A new node whose process ended once its first block was stored, before any of its accounts were: no record comes before that block.</summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task TheFirstBlock_StoredAndNotApplied_IsAppliedAtTheStart(bool stopped)
        {
            DbContext.DB_AccountStateTrei.DropCollection(BlockApplyRecord.Collection);
            StateData.GetAccountStateTrei().DeleteAll();
            WorldTrei.GetWorldTrei().DeleteAll();
            BlockchainData.GetBlocks().DeleteAll();
            Globals.LastBlock = new VfxBlock { Height = -1 };
            StateData.NoteStateAppliedThrough(-1);
            var payments = Casters.Take(3).Select(c => new VfxTx
            {
                Amount = 1_000.0M, Fee = 0.0M, FromAddress = "rbx_genesis_transaction", ToAddress = c.Address, Signature = "COINBASE_TX",
                Timestamp = _began, TransactionType = TransactionType.TX
            }).ToList();
            payments.ForEach(p => p.Build());
            if (stopped) BlockApplyRecord.BeforeStepForTests = (s, h) => { if (h == 0 && s == BlockApplyRecord.Step.Applying) KeepFiles(); };
            await Take(BlockData.CreateGenesisBlock(payments));
            BlockApplyRecord.BeforeStepForTests = null;
            var rows = Rows();
            Assert.All(payments, p => Assert.Equal(1_000M, StateData.GetSpecificAccountStateTrei(p.ToAddress).Balance));

            await StartAgain(fromKept: stopped);

            Assert.Equal(0, Tip);
            Assert.All(payments, p => Assert.Equal(1_000M, StateData.GetSpecificAccountStateTrei(p.ToAddress)?.Balance));
            AssertSame(rows, Rows());
            Assert.Equal(0, StateData.StateAppliedThrough);
            Assert.False(StateTreiStatusService.NeedsRepair());
            Assert.Equal(BlockApplyRecord.Tip.Done, BlockApplyRecord.Of(Globals.LastBlock));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ABlockCutOffBetweenItsWrites_FlagsTheStateForARepair_AndIsNotAppliedAgain(bool settling)
        {
            await KeepFilesDuring(DueAt, keep =>
            {
                if (settling) StateData.SettleRowForTests = _ => keep();
                else StateData.ApplyStepForTests = h => { if (h == DueAt) keep(); };
            });
            await StartAgain();
            var rows = Rows();

            Assert.True(StateTreiStatusService.NeedsRepair());
            Assert.Equal(DueAt - 1, StateData.StateAppliedThrough);
            await StartAgain(fromKept: false);                    // and again: the state is left as it is until it is repaired
            Assert.True(StateTreiStatusService.NeedsRepair());
            AssertSame(rows, Rows());

            await RebuildAtStartup();
            AssertSettled(Rows());
            Assert.True(StateTreiStatusService.IsSynced());
            Assert.Equal(BlockApplyRecord.Tip.Done, BlockApplyRecord.Of(Globals.LastBlock));
        }

        /// <summary>Nothing is applied or settled a second time by a start that finds the last block done, or that finds no record of it.</summary>
        [Theory]
        [InlineData("done")]
        [InlineData("no record")]
        [InlineData("applied by a release without the record")]
        public async Task AFinishedBlock_IsLeftAsItIs(string how)
        {
            await StartTheChain();
            await BlocksThrough(DueAt);
            if (how == "no record") DbContext.DB_AccountStateTrei.DropCollection(BlockApplyRecord.Collection);
            else if (how != "done") BlockApplyRecord.DoneThrough(DueAt - 1);
            var rows = Rows();

            await StartAgain(fromKept: false);

            AssertSame(rows, Rows());
            Assert.Equal(DueAt, StateData.StateAppliedThrough);
            Assert.False(StateTreiStatusService.NeedsRepair());
            Assert.Equal(BlockApplyRecord.Tip.Done, BlockApplyRecord.Of(Globals.LastBlock));
        }

        /// <summary>
        /// A block a rollback removed is taken again, and the node stops before it is applied: the start applies it, as any other. So it does
        /// where the fast rollback could not write what says which block the state is of, and a snapshot was restored instead. With no
        /// snapshot such a rollback fails, and the state is flagged.
        /// </summary>
        [Theory]
        [InlineData(1, "")]
        [InlineData(2, "")]
        [InlineData(1, "the state's mark")]
        [InlineData(1, "the record")]
        public async Task ABlockTakenAgainAfterARollback_AndNotAppliedYet_IsAppliedAtTheStart(int removed, string fails)
        {
            await StartTheChain();
            Globals.FinalityVoteHeight = long.MaxValue;
            await Take(Made(Signed(Casters[2], NewKey().Address, 0.25M, 102)));
            if (fails != "") await StateSnapshotService.UpdateCycleAsync(Tip, Globals.LastBlock.Hash);
            var blocks = new List<VfxBlock>();
            for (var i = 0; i < removed; i++)
            {
                blocks.Add(Made(Signed(Casters[i], NewKey().Address, 0.25M, 103 + i)));
                await Take(blocks[^1]);
            }
            var failed = 0;
            void FailOnce() { if (failed++ == 0) throw new IOException("the disk did not take it"); }
            if (fails == "the state's mark") WorldTrei.BeforeWriteForTests = FailOnce;
            if (fails == "the record") BlockApplyRecord.BeforeStepForTests = (s, h) => { if (s == BlockApplyRecord.Step.Done) FailOnce(); };
            try { Assert.True(await BlockRollbackUtility.RollbackBlocksFast(removed)); }
            finally { WorldTrei.BeforeWriteForTests = null; }
            Assert.Equal(fails != "", failed > 0);
            Assert.Equal(102, Tip);

            foreach (var block in blocks.SkipLast(1)) await Take(block);
            BlockApplyRecord.BeforeStepForTests = (s, h) => { if (h == 102 + removed && s == BlockApplyRecord.Step.Applying) KeepFiles(); };
            await Take(blocks[^1]);
            var rows = Rows();
            await StartAgain();

            Assert.Equal(102 + removed, Tip);
            AssertSame(rows, Rows());
            Assert.Equal(Tip, StateData.StateAppliedThrough);
            Assert.False(StateTreiStatusService.NeedsRepair());
            Assert.Equal(BlockApplyRecord.Tip.Done, BlockApplyRecord.Of(Globals.LastBlock));
        }

        [Theory]
        [InlineData("the state's mark")]
        [InlineData("the record")]
        public async Task ARollbackThatCannotSayWhichBlockTheStateIsOf_FailsWithoutASnapshot_AndFlagsTheState(string fails)
        {
            await StartTheChain();
            Globals.FinalityVoteHeight = long.MaxValue;
            await Take(Made(Signed(Casters[2], NewKey().Address, 0.25M, 102)));
            StateSnapshotService.InvalidateAbove(-1);
            void Fail() => throw new IOException("the disk did not take it");
            if (fails == "the state's mark") WorldTrei.BeforeWriteForTests = Fail;
            else BlockApplyRecord.BeforeStepForTests = (s, h) => { if (s == BlockApplyRecord.Step.Done) Fail(); };
            try { Assert.False(await BlockRollbackUtility.RollbackBlocksFast(1)); }
            finally { WorldTrei.BeforeWriteForTests = null; BlockApplyRecord.BeforeStepForTests = null; }
            Assert.True(StateTreiStatusService.NeedsRepair());
        }

        /// <summary>A restore that cannot record the block it ends at does not report success, and the node takes no block over the state.</summary>
        [Fact]
        public async Task ARestoreThatCannotRecordItsBlock_IsNotReportedAsDone()
        {
            await StartTheChain();
            Globals.FinalityVoteHeight = long.MaxValue;
            await StateSnapshotService.UpdateCycleAsync(Tip, Globals.LastBlock.Hash);
            await Take(Made(Signed(Casters[0], NewKey().Address, 0.25M, 102)));
            BlockApplyRecord.BeforeStepForTests = (s, h) => { if (s == BlockApplyRecord.Step.Done && h == 101) throw new IOException("the disk did not take it"); };
            try
            {
                Assert.False(await SnapshotRestoreUtility.TryRestoreAsync(101));
                Assert.True(SnapshotRestoreUtility.StateDestroyedByFailedRestore);
                Assert.False(StateTreiStatusService.IsSynced());
            }
            finally
            {
                BlockApplyRecord.BeforeStepForTests = null;
                SnapshotRestoreUtility.ClearStateDestroyed();
            }
        }

        /// <summary>
        /// The files copied for other nodes ("snapshot") leave the settings out, which hold how the last run ended. Those of a run that was cut
        /// off are not copied; those of one that ended in order are, and a node started from them holds the same state.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task TheChainsFiles_AreCopiedForOtherNodes_OnlyAfterARunThatEndedInOrder(bool inOrder)
        {
            await StartTheChain();
            Assert.True(await Settings.RecordStartAsync());
            await BlocksThrough(DueAt - 1);
            StateSnapshotService.InvalidateAbove(-1);
            if (!inOrder) BlockApplyRecord.BeforeStepForTests = (s, h) => { if (h == DueAt && s == BlockApplyRecord.Step.Applying) KeepFiles(); };
            await BlocksThrough(DueAt);
            BlockApplyRecord.BeforeStepForTests = null;
            var rows = Rows();
            if (inOrder)
            {
                Settings.MarkCleanShutdown();
                KeepFiles();
            }
            DbContext.CloseDB();
            Copy(KeptFiles, Files);

            await LocalDbSnapshotService.CreateChainSnapshotAsync();

            var copies = Path.Combine(Files, "snapshots");
            var made = Directory.Exists(copies) ? Directory.GetDirectories(copies) : Array.Empty<string>();
            DbContext.Initialize();
            Assert.Equal(inOrder, Settings.GetSettings()!.CorrectShutdown); // this node's own mark is as it was
            if (!inOrder)
            {
                Assert.Empty(made);
                return;
            }
            var copy = Assert.Single(made);
            Assert.False(File.Exists(Path.Combine(copy, DbContext.RSRV_DB_SETTINGS)));
            DbContext.CloseDB();
            foreach (var file in Directory.GetFiles(copy)) File.Copy(file, Path.Combine(KeptFiles, Path.GetFileName(file)), overwrite: true);
            await StartAgain();
            Assert.Equal(DueAt, Tip);
            AssertSame(rows, Rows());
            Assert.False(StateTreiStatusService.NeedsRepair());
        }

        /// <summary>While the state waits for a repair no block is recorded as done, so the record still tells where a write was lost.</summary>
        [Fact]
        public async Task ABlockTakenWhileTheStateWaitsForARepair_IsNotRecordedAsDone()
        {
            await StartTheChain();
            await BlocksThrough(SentAt);
            Assert.Equal(BlockApplyRecord.Tip.Done, BlockApplyRecord.Of(Globals.LastBlock));
            StateTreiStatusService.SetIncompleteApply("A block's writes may be missing.");
            await BlocksThrough(SentAt + 1);
            Assert.Equal(SentAt + 1, Tip);
            Assert.NotEqual(BlockApplyRecord.Tip.Done, BlockApplyRecord.Of(Globals.LastBlock));
        }

        /// <summary>The node's own start finishes the last block as soon as it is read, before anything reads the state or takes a block.</summary>
        [Fact]
        [Trait("Category", "CodeRules")]
        public void TheNodesStart_FinishesTheLastBlock_AsSoonAsItIsRead()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null && !File.Exists(Path.Combine(dir.FullName, "VerifiedXCore", "Program.cs"))) dir = dir.Parent;
            var program = File.ReadAllText(Path.Combine(dir!.FullName, "VerifiedXCore", "Program.cs"));
            Assert.Matches(@"\n\s*StartupService\.SetLastBlock\(\);[^\n]*\n\s*await StartupService\.FinishLastBlockAsync\(\);", program);
        }

        [Fact]
        public async Task AStateHoldingABlockTheStoreLost_IsFlaggedForARepair()
        {
            await StartTheChain();
            await BlocksThrough(DueAt);
            KeepBlocksThrough(DueAt - 1);
            await StartAgain(fromKept: false);
            Assert.Equal(DueAt - 1, Tip);
            Assert.True(StateTreiStatusService.NeedsRepair());
        }

        [Fact]
        public async Task ABlockWhoseApplyCannotBeRecorded_IsNotApplied_AndTheStateIsFlagged()
        {
            await StartTheChain();
            await BlocksThrough(SentAt);
            var before = Contents(Rows());
            var block = Made(Signed(Casters[0], NewKey().Address, 0.25M, Tip + 1));
            BlockApplyRecord.BeforeStepForTests = (s, _) => { if (s == BlockApplyRecord.Step.Applying) throw new IOException("the state database takes no write"); };
            await Take(block);
            BlockApplyRecord.BeforeStepForTests = null;
            Assert.Equal(before, Contents(Rows()));
            Assert.True(StateTreiStatusService.NeedsRepair());
        }

        /// <summary>
        /// The one-time rebuild of the privacy store at a start reads every stored block. One that was not applied yet has its private
        /// transactions there afterwards, and is not applied over them; one without any is finished as usual.
        /// </summary>
        [Theory]
        [InlineData(TransactionType.TX, false)]
        [InlineData(TransactionType.VFX_SHIELD, true)]
        public async Task AnUnappliedBlockWhosePrivateTransactionsWereRebuilt_IsNotAppliedOverThem(TransactionType type, bool flagged)
        {
            await StartTheChain();
            var block = Paying(Tip + 1, (NewKey().Address, 0.25M));
            block.Transactions[0].TransactionType = type;
            BlockchainData.GetBlocks().InsertSafe(block);
            await Privacy.PrivacyDbRebuildService.EnsureRebuiltOnceAtStartupAsync(_ => { });
            Assert.True(File.Exists(Path.Combine(Files, Privacy.PrivacyDbRebuildService.RebuiltMarkerFileName)));

            await StartAgain(fromKept: false);

            Assert.Equal(block.Height, Tip);
            Assert.Equal(flagged, StateTreiStatusService.NeedsRepair());
            Assert.Equal(flagged ? block.Height - 1 : block.Height, StateData.StateAppliedThrough);
        }

        /// <summary>A rollback, a restore and a rebuild leave a state as of the block they end at, and the record says so.</summary>
        [Fact]
        public async Task EveryRouteThatMovesTheState_LeavesItsLastBlockDone()
        {
            void IsDone(long at)
            {
                Assert.Equal(at, Tip);
                Assert.Equal(BlockApplyRecord.Tip.Done, BlockApplyRecord.Of(Globals.LastBlock));
            }
            await StartTheChain();
            Globals.FinalityVoteHeight = long.MaxValue;
            IsDone(101);
            await StateSnapshotService.UpdateCycleAsync(Tip, Globals.LastBlock.Hash);
            await Take(Made(Signed(Casters[0], NewKey().Address, 0.25M, 102)));
            await Take(Made(Signed(Casters[1], NewKey().Address, 0.25M, 103)));
            IsDone(103);
            Assert.True(await BlockRollbackUtility.RollbackBlocksFast(1));
            IsDone(102);
            Assert.True(await SnapshotRestoreUtility.TryRestoreAsync(101));
            IsDone(101);
            await RebuildAtStartup();
            IsDone(101);
        }
    }
}
