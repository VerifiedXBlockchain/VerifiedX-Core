namespace VerifiedXCore.Data
{
    /// <summary>
    /// Ambient block height used to stamp <c>LastModifiedHeight</c> on AccountStateTrei /
    /// SmartContractStateTrei records as they are written (see
    /// <see cref="Extensions.StateTreiStampExtensions"/>).
    ///
    /// Set by StateData.UpdateTreis for the block being applied, and by rollback/reserve paths.
    /// When no height is set, writes fall back to <c>Globals.LastBlock.Height + 1</c> — an
    /// intentional over-stamp: a too-high stamp only causes an unchanged record to be copied
    /// into the next snapshot cycle (harmless), while a too-low stamp would make the snapshot
    /// diff miss the change (silent corruption).
    ///
    /// All state mutations run under the block-processing/recovery guards (single writer),
    /// so a simple static is sufficient.
    /// </summary>
    public static class StateWriteContext
    {
        private const long Unset = -1;
        private static long _currentHeight = Unset;

        public static void SetHeight(long height) => Interlocked.Exchange(ref _currentHeight, height);

        public static void Clear() => Interlocked.Exchange(ref _currentHeight, Unset);

        /// <summary>
        /// Stamps the writes made until disposal with <paramref name="height"/>, whatever block this node has loaded as its
        /// last, and then puts back the height that was set before (none, outside a block's application).
        /// </summary>
        public static IDisposable WritingAt(long height)
        {
            var before = Interlocked.Exchange(ref _currentHeight, height);
            return new WritingScope(before);
        }

        private sealed class WritingScope : IDisposable
        {
            private readonly long _before;
            public WritingScope(long before) => _before = before;
            public void Dispose() => Interlocked.Exchange(ref _currentHeight, _before);
        }

        /// <summary>
        /// The height of the block whose state is being written now: the one set (by UpdateTreis for the block being applied,
        /// by a settlement for the block it settles after, WritingAt), or, with none set, the block after the one this node has
        /// loaded. For reading the height; a write stamps its row with <see cref="WriteHeight"/>.
        /// </summary>
        public static long StampHeight
        {
            get
            {
                var h = Interlocked.Read(ref _currentHeight);
                return h != Unset ? h : Globals.LastBlock.Height + 1;
            }
        }

        /// <summary>
        /// The height a row of the state being written now is stamped with (<see cref="StampHeight"/>). Every write of the
        /// chain's state is made with a height set. A write with none set falls back to the block after the one this node has
        /// loaded, which on a replay (a rebuild at startup, a restore) is not the block being applied: a row stamped below where
        /// the checkpoint's set hash reads is missed, by a node whose fold had read the row before and not by one whose fold had
        /// not. Such a write is reported (<see cref="UnstampedWrites"/>, a logged error; tests fail on it), not refused.
        /// </summary>
        public static long WriteHeight
        {
            get
            {
                if (Interlocked.Read(ref _currentHeight) == Unset) NoteUnstamped();
                return StampHeight;
            }
        }

        /// <summary>The state writes made with no height set (see <see cref="StampHeight"/>).</summary>
        public static long UnstampedWrites => Interlocked.Read(ref _unstamped);
        private static long _unstamped;

        /// <summary>Test seam: runs at each state write made with no height set (a test that sets it to throw fails on one).</summary>
        internal static Action? UnstampedWriteForTests;

        private static void NoteUnstamped()
        {
            Interlocked.Increment(ref _unstamped);
            UnstampedWriteForTests?.Invoke();
            Utilities.ErrorLogUtility.LogError($"A state row was written with no block height set; stamped {Globals.LastBlock.Height + 1}, the block after this node's last. {Environment.StackTrace}", "StateWriteContext.StampHeight");
        }

        private static long _settlingAfter = Unset;

        /// <summary>
        /// Height a delayed reserve row's status change belongs to (Models.ReserveStatusChange): the block being applied, or,
        /// while the rows that fell due after a block are settled, that block. Settlement runs after its block is stored and
        /// before the snapshot cycle at that height, so the cycle takes it in.
        /// </summary>
        public static long StatusHeight
        {
            get
            {
                var h = Interlocked.Read(ref _settlingAfter);
                return h != Unset ? h : StampHeight;
            }
        }

        /// <summary>Marks the status changes made until disposal as those of the rows that fell due after block <paramref name="height"/>.</summary>
        public static IDisposable SettlingAfter(long height)
        {
            Interlocked.Exchange(ref _settlingAfter, height);
            return new SettlingScope();
        }

        private sealed class SettlingScope : IDisposable
        {
            public void Dispose() => Interlocked.Exchange(ref _settlingAfter, Unset);
        }
    }
}
