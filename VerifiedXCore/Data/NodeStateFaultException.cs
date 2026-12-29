namespace VerifiedXCore.Data
{
    /// <summary>
    /// A block-start or block-end step found this node's own state missing something every node that applied the chain
    /// holds (state built by an older release, a store this node failed to write). It is a fault of this node, like a
    /// storage error, so <see cref="StateData.IsNodeLocalFault"/> counts it and the block is flagged as not applied here;
    /// a throw caused by a block's data is the same on every node and does not flag it.
    /// </summary>
    public sealed class NodeStateFaultException : InvalidOperationException
    {
        public NodeStateFaultException(string message, Exception? inner = null) : base(message, inner) { Watch.Current.Value?.Note(this); }

        /// <summary>
        /// Whether a fault of this node arose while something was being judged (<see cref="Watching"/>): seen whether or not
        /// a catch on the way then answered for it, so a verdict reached through one is known to be no verdict.
        /// </summary>
        public sealed class Watch : IDisposable
        {
            internal static readonly AsyncLocal<Watch?> Current = new();
            private readonly Watch? _outer;
            private bool _disposed;

            internal Watch(Watch? outer) => _outer = outer;

            /// <summary>The first fault seen, or null.</summary>
            public NodeStateFaultException? Seen { get; private set; }

            /// <summary>
            /// Whether a store had no room for a query (<see cref="StateData.IsStoreFull"/>). It passes by itself, so what a catch made
            /// of it is not kept either way: a check that passed by it may be one the other nodes refuse.
            /// </summary>
            public bool StoreWasFull { get; private set; }

            /// <summary>
            /// Whether a store's engine failed at a query. What a catch made of that is not kept either way before a block is taken: a
            /// guard that passed by it may refuse the block on the other nodes. While one is applied, a step that went on without its
            /// row left out what it writes. Not at a read of this node's own (<see cref="ReadingOwnRecord"/>).
            /// </summary>
            public bool StoreFailed { get; private set; }

            /// <summary>
            /// Whether this node was out of memory as it read a text (<see cref="StateData.IsOutOfMemory"/>). It passes by itself, as
            /// <see cref="StoreWasFull"/> does, and is taken the same way: a rule that read nothing passed what it did not read.
            /// </summary>
            public bool LackedMemory { get; private set; }

            internal void NoteStoreFailed()
            {
                if (_disposed) return;
                StoreFailed = true;
                _outer?.NoteStoreFailed();
            }

            internal void Note(NodeStateFaultException fault)
            {
                if (_disposed) return;
                Seen ??= fault;
                StoreWasFull |= StateData.IsStoreFull(fault.InnerException);
                LackedMemory |= fault.InnerException is OutOfMemoryException;
                _outer?.Note(fault);
            }

            public void Dispose()
            {
                _disposed = true;
                Current.Value = _outer;
            }
        }

        [ThreadStatic] private static int _ownRecords;

        /// <summary>
        /// Until disposed, this thread reads what this node keeps for itself, in a reader that has an answer for when it cannot be read
        /// which a node may go on with. A row that cannot be read there, by the engine or by the mapper, is then noted in no watch: a
        /// damaged row stays damaged, and the node would take no block any more, or count the state as cut short that each block after it
        /// wrote in full.
        /// </summary>
        internal static OwnRecord ReadingOwnRecord() => new(true);

        internal readonly ref struct OwnRecord
        {
            internal OwnRecord(bool _) => _ownRecords++;
            public void Dispose() => _ownRecords--;
        }

        /// <summary>
        /// A stored row that no longer decodes throws, from LiteDB's mapper, what a transaction's own data throws (format, cast,
        /// overflow), and a rule's catch may answer for it before any classifier sees it. Every exception is announced on its
        /// thread before a catch runs: inside a watch, one thrown while the mapper decodes a stored document is noted as a
        /// fault of this node there, so the verdict reached through it is known to be none. So is one the store's engine throws at a
        /// query, and a query the store had no room for (<see cref="StateData.IsStoreFull"/>), which says nothing about what was asked.
        /// </summary>
        private static void OnFirstChance(object? sender, System.Runtime.ExceptionServices.FirstChanceExceptionEventArgs e)
        {
            try
            {
                if (e.Exception is OutOfMemoryException lack) VerifiedXCore.Trillium.TrilliumRepl.NoteLackOfMemory(lack);
                if (Watch.Current.Value == null || e.Exception is NodeStateFaultException) return;
                if (StateData.IsStoreFull(e.Exception))
                {
                    if (StoreRoom.IsAskedAgain(e.Exception)) return; // a block's work waits for room: no answer yet
                    _ = new NodeStateFaultException($"this node's store had no room for a query: {e.Exception.Message}", e.Exception);
                    return;
                }
                if (_ownRecords > 0) return; // its reader has an answer for it
                // What the mapper throws for a row it cannot build (a value that does not convert, a shape that does not fit the
                // class), and whatever the engine throws at a query, a failed read of the disk too. Both throw what is the
                // runtime's or LiteDB's own; the stack, which costs more, is looked at for nothing else.
                var library = e.Exception.GetType().Assembly;
                if (library != typeof(Exception).Assembly && library != typeof(LiteDB.LiteException).Assembly) return;
                var stack = new System.Diagnostics.StackTrace(1, false); // from what threw on, without this method
                var failed = StateData.IsStoreQueryFailure(e.Exception, stack);
                if (!failed && !StateData.IsStoreDecodeFailure(stack)) return;
                if (failed) Watch.Current.Value.NoteStoreFailed();
                _ = new NodeStateFaultException($"a stored row could not be read on this node: {e.Exception.Message}", e.Exception);
            }
            catch (Exception) { }
        }

        private static int _firstChanceHooked;

        /// <summary>Whether a fault of this node has been seen inside the watch now open on this flow (none open: false).</summary>
        public static bool SeenInCurrentWatch => Watch.Current.Value?.Seen != null;

        /// <summary>Starts watching for faults of this node in the calls made from here (async ones included) until disposed.</summary>
        public static Watch Watching()
        {
            Hook();
            var watch = new Watch(Watch.Current.Value);
            Watch.Current.Value = watch;
            return watch;
        }

        /// <summary>From here on every exception is looked at as it is thrown (<see cref="OnFirstChance"/>).</summary>
        internal static void Hook()
        {
            if (Volatile.Read(ref _firstChanceHooked) == 0 && Interlocked.Exchange(ref _firstChanceHooked, 1) == 0)
                AppDomain.CurrentDomain.FirstChanceException += OnFirstChance;
        }

        /// <summary>
        /// A read of this node's own store that takes nothing from a transaction but a key: whatever it throws (a disk or
        /// lock fault, a closed database, a row that no longer reads) is a fault of this node, thrown as one, never an
        /// answer such as "nothing recorded". In validation the transaction or block is then not taken now and is asked
        /// again; in a block's apply the step fails and the block is flagged.
        /// </summary>
        public static T OnRead<T>(string what, Func<T> read)
        {
            try { return read(); }
            catch (NodeStateFaultException) { throw; }
            catch (Exception ex) { throw new NodeStateFaultException($"{what} could not be read on this node: {ex.Message}", ex); }
        }
    }
}
