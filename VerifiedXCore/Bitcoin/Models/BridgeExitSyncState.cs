using LiteDB;
using VerifiedXCore.Data;

namespace VerifiedXCore.Bitcoin.Models
{
    /// <summary>
    /// Cursor for Base <c>ExitBurned</c> log polling (demo bridge-back).
    /// </summary>
    public class BridgeExitSyncState
    {
        [BsonId]
        public int Id { get; set; } = 1;

        /// <summary>Last Base block number fully scanned for ExitBurned logs.</summary>
        public long LastScannedBlock { get; set; }

        /// <summary>
        /// The hash of <see cref="LastScannedBlock"/> as the providers gave it when the cursor moved there; null or empty
        /// when it was not read (a row from before hashes were kept, or a cursor set by a rescan or a rewind). A block number
        /// alone does not say which block was read: the watch compares this with the chain before it reads on, and goes
        /// back when the chain holds another block at that height (BaseBridgeExitWatchService).
        /// </summary>
        public string? LastScannedBlockHash { get; set; }

        /// <summary>
        /// Earlier positions of the cursor with their hashes, oldest first, at most <see cref="MaxMarks"/>: where the watch
        /// goes back to, the newest one the chain still holds, when the block at the cursor is no longer the one read.
        /// </summary>
        public List<BridgeExitCursorMark> Marks { get; set; } = new();

        /// <summary>The most earlier positions kept.</summary>
        public const int MaxMarks = 64;

        /// <summary>Moves the cursor forward to a block that was read, with its hash; the position left becomes a mark.</summary>
        public void Advance(long block, string hash)
        {
            if (!string.IsNullOrEmpty(LastScannedBlockHash))
            {
                Marks.Add(new BridgeExitCursorMark { Block = LastScannedBlock, Hash = LastScannedBlockHash });
                if (Marks.Count > MaxMarks) Marks.RemoveRange(0, Marks.Count - MaxMarks);
            }
            LastScannedBlock = block;
            LastScannedBlockHash = string.IsNullOrEmpty(hash) ? null : hash;
        }

        /// <summary>Sets the cursor to a block whose hash was not read (a rescan, a rewind, a block passed over): reading goes on from there.</summary>
        public void MoveTo(long block)
        {
            LastScannedBlock = block;
            LastScannedBlockHash = null;
            Marks.RemoveAll(m => m.Block >= block);
        }

        /// <summary>
        /// Burns this node read on Base and handed to the casters' consensus that the chain has not yet redeemed, each with
        /// the Base block it was read in, kept until the chain redeems or refunds it. A caster holds a burn's work only in
        /// memory; after a restart its catch-up reader reads Base again from the oldest of these, however far behind the cursor that is,
        /// except one more than a day old whose fields were kept, which is handed back from them (BaseBridgeExitWatchService.ConsumeRewind).
        /// </summary>
        public List<OpenBridgeBurn> OpenBurns { get; set; } = new();

        /// <summary>
        /// The Base blocks of the oldest and the newest burn this node handed on but did not keep in <see cref="OpenBurns"/>
        /// because the list was full; null when there is none. A restart reads Base again from the oldest of these as well
        /// (BaseBridgeExitWatchService.ConsumeRewind), so the burns that fill the list cannot put another out of its reach.
        /// While the node handles burns the range is also handed to the catch-up reader every so often
        /// (BaseBridgeExitWatchService.ConsumeLeftOut): reading it sets it again only for the burns in it still open and
        /// still left out, so it is cleared once none is.
        /// </summary>
        public long? LeftOutFromBlock { get; set; }
        public long? LeftOutToBlock { get; set; }

        /// <summary>
        /// The Base blocks the catch-up reader has still to read again, below the cursor: the oldest and the newest; null
        /// when there are none. A restart, or the node beginning to handle burns, adds the stretch it reads again here
        /// instead of moving the cursor back, so new burns are read at the head meanwhile. The reader reads the newest
        /// first and moves the newest down as it reads (BaseBridgeExitWatchService.CatchUpAsync), so the last stretch is
        /// read before an older range kept with it; a restart goes on from where it got to.
        /// </summary>
        public long? CatchUpFromBlock { get; set; }
        public long? CatchUpToBlock { get; set; }

        /// <summary>
        /// Blocks added above the place the catch-up reader had got to in <see cref="CatchUpFromBlock"/> (a restart's last
        /// stretch while an older range was being read), oldest and newest; null when there are none. Read first, newest
        /// first; the older range then goes on from its place (BaseBridgeExitWatchService.AddToCatchUp).
        /// </summary>
        public long? CatchUpRecentFromBlock { get; set; }
        public long? CatchUpRecentToBlock { get; set; }

        /// <summary>
        /// Base blocks the cursor moved past without their logs being read: the providers failed on the block alone many
        /// times while they read the next. Each is read again on its own until enough providers read it, and is cleared
        /// only by a read made while the node is a caster that kept and handed on every burn in it (that read, or the
        /// cursor's after a rescan moved it back). At most <see cref="MaxUnreadBlocks"/>; while the list is full, the
        /// cursor waits at a block that cannot be read instead of moving past it (BaseBridgeExitWatchService).
        /// </summary>
        public List<long> UnreadBlocks { get; set; } = new();

        /// <summary>The most blocks kept to be read again.</summary>
        public const int MaxUnreadBlocks = 1_000;

        private const string CollectionName = "rsrv_bridge_exit_sync";

        public static BridgeExitSyncState GetOrCreate()
        {
            var col = DbContext.DB_vBTC.GetCollection<BridgeExitSyncState>(CollectionName);
            var row = col.FindById(1);
            if (row != null) return row;
            row = new BridgeExitSyncState { Id = 1, LastScannedBlock = 0 };
            col.Insert(row);
            return row;
        }

        public static void Save(BridgeExitSyncState state)
        {
            var col = DbContext.DB_vBTC.GetCollection<BridgeExitSyncState>(CollectionName);
            col.Upsert(state);
        }
    }

    /// <summary>A position the cursor held, with the hash of the block there (BridgeExitSyncState.Marks).</summary>
    public class BridgeExitCursorMark
    {
        public long Block { get; set; }
        public string Hash { get; set; } = "";
    }

    /// <summary>A burn handed to the casters' consensus and not yet redeemed on the chain (BridgeExitSyncState.OpenBurns).</summary>
    public class OpenBridgeBurn
    {
        public string BurnId { get; set; } = "";
        public long BaseBlock { get; set; }

        /// <summary>
        /// The burn as this node read it on Base, so that the watch can hand it back to the casters' consensus while the
        /// node runs (BaseBridgeExitWatchService.RetakeOpenBurns). Null on a burn kept before these were: it is taken
        /// again only when Base is read past it, which fills them in.
        /// </summary>
        public VerifiedXCore.Bitcoin.Services.BurnExitConsensusService.BurnExitType? ExitType { get; set; }
        public decimal Amount { get; set; }
        public string Burner { get; set; } = "";
        /// <summary>The Bitcoin address of a Bitcoin exit, or the VFX address of a pool unlock.</summary>
        public string Destination { get; set; } = "";

        /// <summary>
        /// Whether the burn's fields were kept, so it can be handed back without reading Base. Its destination may be empty:
        /// a Bitcoin exit may have burned to one that is empty once trimmed (Globals.BridgeUnpayableBurnRefundHeight refunds
        /// it), and a destination longer than a burn alert carries is kept as none (BaseBridgeExitWatchService.NoteOpenBurn).
        /// The round reads the burn's own destination from Base.
        /// </summary>
        public bool CanBeRetaken => ExitType != null && Amount > 0 && !string.IsNullOrEmpty(Burner);

        /// <summary>
        /// This node's VFX tip when it first found the chain holding the burn's redemption (or, for one older than a day of
        /// Base blocks, its refund); 0 while it does not. The tip is at or above the block that holds it, so the burn is
        /// dropped once that tip is final and the chain still holds it (BurnExitConsensusService.RedemptionWatchOver); a
        /// reorganisation that removes the redemption clears it and the burn stays open.
        /// </summary>
        public long SettledSeenAtVfx { get; set; }
    }
}
