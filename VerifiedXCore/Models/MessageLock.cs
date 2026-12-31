namespace VerifiedXCore.Models
{
    public class MessageLock
    {
        public int BufferCost;

        public int ConnectionCount;

        public long LastRequestTime;

        public int DelayLevel;

        /// <summary>
        /// Highest <see cref="DelayLevel"/> a peer reaches: its answers are held at most 500 ms x 2^(MaxDelayLevel-1) = 4 s,
        /// less than the 5 to 10 seconds its calls wait for an answer. Without a ceiling a peer calling a few times a second
        /// climbed in minutes to answers held for hours or days, then past the shift's range into negative delays that
        /// failed every call, and the peer could never reconnect to this node until it restarted.
        /// </summary>
        public const int MaxDelayLevel = 4;

        private readonly object _pace = new();

        /// <summary>
        /// Records a request that arrives at <paramref name="now"/> (milliseconds): one less than a second after the last
        /// raises the level by one, up to <see cref="MaxDelayLevel"/>; a quiet spell lowers it by one for each whole second
        /// it lasted. It came down by only one per call, whatever the quiet before it, so a level once high stayed high.
        /// </summary>
        public void RecordRequest(long now)
        {
            lock (_pace)
            {
                var gap = now - LastRequestTime;
                LastRequestTime = now;
                DelayLevel = gap < 1000
                    ? Math.Min(MaxDelayLevel, Math.Max(0, DelayLevel) + 1)
                    : (int)Math.Max(0L, Math.Min(MaxDelayLevel, DelayLevel) - Math.Min(MaxDelayLevel, gap / 1000));
            }
        }

        /// <summary>How long an answer to this peer is held now, in milliseconds: never negative, never above the ceiling.</summary>
        public int DelayMs => DelayFor(Volatile.Read(ref DelayLevel));

        public static int DelayFor(int level) => level <= 0 ? 0 : 500 << (Math.Min(level, MaxDelayLevel) - 1);

        // HAL-16 Fix: Separate semaphores per message type to prevent TXs from blocking blocks
        // Block processing has highest priority - never wait for TXs
        public readonly SemaphoreSlim BlockSemaphore = new SemaphoreSlim(1, 1);
        
        /// <summary>
        /// How long a transaction that was not taken keeps its place among its address's <see cref="TxSemaphore"/>, from when it was begun: as long
        /// as an answer is held at most. That hold runs from a call's arrival, so of many calls open at once the later ones had waited theirs out
        /// when they got a place, and the places passed from one refused transaction to the next without a pause. A new transaction that is
        /// taken gives its place back at once. No call is turned away or answered later for this: the others wait, as before.
        /// </summary>
        public static readonly int RefusedPlaceMs = DelayFor(MaxDelayLevel);

        /// <summary>
        /// Such a place is not given back while a block is judged or applied either, so beside a block no more of an address's refused transactions
        /// are judged than it has places. For at most so long: other work can hold the block lock too, and an honest peer's places come back then.
        /// </summary>
        public const int RefusedPlaceBlockMs = 30_000;

        /// <summary>Looking up a transaction already here is cheap. Give the next call a short pause from the
        /// start of that look-up, with no extra wait beside a block and no delay to the answer itself.</summary>
        public const int KnownPlaceMs = 125;

        private const int TransactionPlaces = 25;
        public readonly SemaphoreSlim TxSemaphore = new SemaphoreSlim(TransactionPlaces, TransactionPlaces);
        internal bool HoldsTransactionPlace => TxSemaphore.CurrentCount < TransactionPlaces;
        
        // General queries and other operations
        public readonly SemaphoreSlim QuerySemaphore = new SemaphoreSlim(2, 2);
        
        // Legacy semaphore - kept for backward compatibility but not used
        [Obsolete("Use message-type-specific semaphores instead")]
        public readonly SemaphoreSlim Semaphore = new SemaphoreSlim(1, 1);
    }
}
