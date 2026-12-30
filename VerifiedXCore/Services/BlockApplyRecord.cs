using LiteDB;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Services
{
    /// <summary>
    /// How far the last block came. A block is stored, applied to the state, and then the reserve payments due at it are settled:
    /// separate writes to separate stores, so a process that ends between them leaves a tip whose state is behind it. One row beside
    /// the state says which of the steps the block had begun and ended, and the next start finishes the block where that is certain
    /// (<see cref="StartupService.FinishLastBlockAsync"/>). A rebuild and a restore have their own marks (StateTreiStatusService) and
    /// write the row when they end.
    ///
    /// A commit only hands its pages to its own store's log writer, so the stores can reach the disk in another order than they were
    /// written in. The row waits for them: a step begins on disk before another store is written, and ends there after them all.
    /// </summary>
    internal static class BlockApplyRecord
    {
        internal const string Collection = "state_last_block";

        internal enum Step { Applying = 1, Applied = 2, Settling = 3, Done = 4 }

        internal sealed class Row
        {
            public int Id { get; set; } = 1;
            public long Height { get; set; }
            public string Hash { get; set; } = "";
            public Step Step { get; set; }
        }

        /// <summary>What the row says of the stored tip.</summary>
        internal enum Tip
        {
            /// <summary>Nothing: no row yet, or one an earlier release's blocks were applied after.</summary>
            Unknown,
            Done,
            /// <summary>Stored, and no write to the state begun.</summary>
            NotApplied,
            /// <summary>Applied in full, and no settlement begun.</summary>
            NotSettled,
            /// <summary>Some of its writes to the state may be missing, or the state holds those of a block the store does not have.</summary>
            CutOff,
        }

        /// <summary>Test seam: runs before a step is written.</summary>
        internal static Action<Step, long>? BeforeStepForTests;

        /// <summary>
        /// The next block is about to be stored: the row of the one before is on disk first, since a stored block over an older row would
        /// read as one that was cut off. Throws when it cannot be there, and the block is then not stored. The first block has none before
        /// it (and a new chain is begun in one transaction, in which no log can be waited for).
        /// </summary>
        internal static void BeforeStoring(Block next)
        {
            if (next.Height > 0) DbContext.DB_AccountStateTrei?.WaitForLog();
        }

        /// <summary>The block is stored, and its first write to the state follows. Throws when it cannot be written: nothing is applied without it.</summary>
        internal static void Applying(Block block)
        {
            DbContext.DB?.WaitForLog(); // never a state ahead of the stored blocks
            Begin(block, Step.Applying);
        }

        /// <summary>Every write of the block to the state was made.</summary>
        internal static void Applied(Block block) => TryEnd(block.Height, block.Hash, Step.Applied);

        /// <summary>Payments are due at the block, and the first write of their settlement follows. Throws when it cannot be written.</summary>
        internal static void Settling(Block block) => Begin(block, Step.Settling);

        /// <summary>
        /// The block's state and settlements are in. Not written while the state waits for a repair: the row then stays where a write
        /// was lost, also where the mark that says so could not be written.
        /// </summary>
        internal static void Done(Block block)
        {
            if (!StateTreiStatusService.NeedsRepair()) TryEnd(block.Height, block.Hash, Step.Done);
        }

        /// <summary>The state is as of the stored block at <paramref name="height"/>, the tip it was at before: a rebuild left it so.</summary>
        internal static void DoneThrough(long height)
        {
            try { TakenBackTo(height); }
            catch (Exception ex) { NotWritten(height, Step.Done, ex); }
        }

        /// <summary>
        /// A rollback or a restore took the state back to the stored block at <paramref name="height"/>. Throws when that cannot be
        /// written: the row would go on naming a removed block as done, and that block, taken again, would read as applied.
        /// </summary>
        internal static void TakenBackTo(long height) => End(height, BlockchainData.StoredBlockHashAt(height) ?? "", Step.Done);

        /// <summary>
        /// The privacy store is about to be rebuilt from every stored block. One that waits to be applied and carries private
        /// transactions has them there afterwards, so it can no longer be applied as a whole. Throws when that cannot be written.
        /// </summary>
        internal static void PrivacyStoreTakesEveryBlock()
        {
            var tip = BlockchainData.GetLastBlock();
            if (tip != null && Of(tip) == Tip.NotApplied && tip.Transactions.Any(t => Privacy.PrivateTransactionTypes.IsPrivateTransaction(t.TransactionType)))
                Applying(tip);
        }

        /// <summary>What the row says of <paramref name="tip"/>, the last block of the store.</summary>
        internal static Tip Of(Block tip)
        {
            if (Rows() is not { } rows) return Tip.Unknown;
            var row = rows.FindById(1);
            if (row == null) return tip.Height == 0 && HoldsNothing() ? Tip.NotApplied : Tip.Unknown;
            if (row.Height > tip.Height) return Tip.CutOff;
            if (row.Height == tip.Height && row.Hash == tip.Hash)
                return row.Step switch { Step.Done => Tip.Done, Step.Applied => Tip.NotSettled, _ => Tip.CutOff };
            if (row.Height != tip.Height - 1 || row.Hash != tip.PrevHash) return Tip.Unknown;
            if (row.Step != Step.Done) return Tip.CutOff;
            // A release without the row ends a block's apply with this too: never apply a block a second time.
            tip.SetOwnStateRoot();
            return WorldTrei.GetWorldTreiRecord()?.StateRoot == tip.StateRoot ? Tip.Unknown : Tip.NotApplied;
        }

        /// <summary>No block was ever applied to the state: under a stored first block, which no row comes before, that block is still to be.</summary>
        private static bool HoldsNothing() => WorldTrei.GetWorldTreiRecord() == null && StateData.GetAccountStateTrei().FindOne(a => true) == null;

        private static ILiteCollection<Row>? Rows() => DbContext.DB_AccountStateTrei?.GetCollection<Row>(Collection);

        private static void Begin(Block block, Step step)
        {
            Write(block.Height, block.Hash, step);
            DbContext.DB_AccountStateTrei.WaitForLog();
        }

        private static void End(long height, string hash, Step step)
        {
            DbContext.DB?.WaitForLog(); // a rollback removed blocks from it
            foreach (var store in StateSnapshotService.StateStores()) store.WaitForLog();
            Write(height, hash, step);
        }

        private static void Write(long height, string hash, Step step)
        {
            BeforeStepForTests?.Invoke(step, height);
            using var room = StoreRoom.ForABlock();
            (Rows() ?? throw new InvalidOperationException("the state database is not open")).Upsert(new Row { Height = height, Hash = hash, Step = step });
        }

        /// <summary>A row left behind has the next start repair a block that was whole; it never has it take a block for whole that is not.</summary>
        private static void TryEnd(long height, string hash, Step step)
        {
            try { End(height, hash, step); }
            catch (Exception ex) { NotWritten(height, step, ex); }
        }

        private static void NotWritten(long height, Step step, Exception ex) =>
            ErrorLogUtility.LogError($"Could not record that block {height} is {(step == Step.Applied ? "applied" : "done")}: {ex.Message}", "BlockApplyRecord");
    }
}
