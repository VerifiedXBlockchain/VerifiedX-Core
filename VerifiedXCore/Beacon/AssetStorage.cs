namespace VerifiedXCore.Beacon
{
    /// <summary>
    /// One count of what the node's NFT asset folder holds, shared by every asset download, so downloads running at once
    /// cannot each spend the same room. A download takes bytes from it before it writes them and gives back what it does
    /// not keep. The folder is walked once and then again at most every <see cref="RecountEvery"/> (or, when a download
    /// is refused, every <see cref="RecountOnRefusalEvery"/>), so files written by other means (thumbnails, a shop's
    /// files) are counted too without walking the folder for each asset. The disk's free space above the floor is read
    /// into a headroom that every byte taken is spent from; it is read again when a reservation would overspend it, and
    /// at least every <see cref="FreeCheckEvery"/> bytes taken, so no reservation is granted past the floor.
    /// </summary>
    internal static class AssetStorage
    {
        private static readonly object Gate = new();
        private static long _onDisk;            // the folder at its last count, plus downloads finished since
        private static long _inFlight;          // taken by downloads still being written
        private static DateTime _countedAt = DateTime.MinValue;
        private static long? _headroom;         // free space above the floor at its last reading, less what was taken since
        private static long _takenSinceFreeCheck;

        internal static TimeSpan RecountEvery = TimeSpan.FromMinutes(5);
        internal static TimeSpan RecountOnRefusalEvery = TimeSpan.FromSeconds(30);
        internal static long FreeCheckEvery = 8L * 1024 * 1024;

        /// <summary>The count is taken again at the next download. Tests call it after changing the folder by hand.</summary>
        internal static void ForgetCount()
        {
            lock (Gate)
            {
                _countedAt = DateTime.MinValue;
                _headroom = null;
            }
        }

        /// <summary>
        /// A download's place in the count. Bytes it takes and does not keep (it is refused, breaks off, or turns out
        /// shorter than announced) are given back when it is disposed.
        /// </summary>
        internal sealed class Reservation : IDisposable
        {
            private readonly string _assetsFolder;
            private bool _done;
            internal long Taken { get; private set; }

            internal Reservation(string assetsFolder) => _assetsFolder = assetsFolder;

            /// <summary>Whether the folder bound and the disk leave any room at all.</summary>
            internal bool AnyRoom() => Take(0, takeIt: false, anyRoom: true);

            /// <summary>Takes <paramref name="bytes"/> more for this download, or nothing and false when they do not fit.</summary>
            internal bool TryTake(long bytes) => Take(bytes, takeIt: true, anyRoom: false);

            /// <summary>Takes what this download has written past what it has taken already.</summary>
            internal bool Cover(long written) => written <= Taken || TryTake(written - Taken);

            private bool Take(long bytes, bool takeIt, bool anyRoom)
            {
                lock (Gate)
                {
                    if (DateTime.UtcNow - _countedAt > RecountEvery)
                        Recount(_assetsFolder);
                    if (!Fits(bytes, anyRoom) && DateTime.UtcNow - _countedAt > RecountOnRefusalEvery)
                    {
                        Recount(_assetsFolder);
                        _headroom = null;
                    }
                    if (!Fits(bytes, anyRoom))
                        return false;
                    if (takeIt)
                    {
                        Taken += bytes;
                        _inFlight += bytes;
                        _headroom -= bytes;
                        _takenSinceFreeCheck += bytes;
                    }
                    return true;
                }
            }

            /// <summary>
            /// Whether <paramref name="bytes"/> more fit under the folder bound and within the free-disk headroom. When
            /// the headroom is read, the bytes running downloads have taken are set against it, written or not: the floor
            /// errs towards refusing.
            /// </summary>
            private bool Fits(long bytes, bool anyRoom)
            {
                var counted = _onDisk + _inFlight + bytes;
                if (anyRoom ? counted >= BeaconClient.MaxStoredAssetBytes : counted > BeaconClient.MaxStoredAssetBytes)
                    return false;
                if (_headroom is not long left || (anyRoom ? left <= 0 : left < bytes) || _takenSinceFreeCheck >= FreeCheckEvery)
                {
                    _headroom = new DriveInfo(_assetsFolder).AvailableFreeSpace - BeaconClient.MinFreeDiskBytes - _inFlight;
                    _takenSinceFreeCheck = 0;
                }
                return anyRoom ? _headroom > 0 : _headroom >= bytes;
            }

            /// <summary>The download kept a file of <paramref name="written"/> bytes: they stay counted, the rest goes back.</summary>
            internal void Keep(long written)
            {
                lock (Gate)
                {
                    if (_done) return;
                    _done = true;
                    _inFlight -= Taken;
                    _onDisk += written;
                }
            }

            public void Dispose()
            {
                lock (Gate)
                {
                    if (_done) return;
                    _done = true;
                    _inFlight -= Taken;
                }
            }
        }

        /// <summary>
        /// What the folder holds now, every file counted. The part of a running download already written is then counted
        /// twice (in the folder and in <see cref="_inFlight"/>) until the next count: the bound errs towards refusing.
        /// </summary>
        private static void Recount(string assetsFolder)
        {
            long stored = 0;
            var everyFile = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = 0 };
            foreach (var file in new DirectoryInfo(assetsFolder).EnumerateFiles("*", everyFile))
                stored += file.Length;
            _onDisk = stored;
            _countedAt = DateTime.UtcNow;
        }
    }
}
