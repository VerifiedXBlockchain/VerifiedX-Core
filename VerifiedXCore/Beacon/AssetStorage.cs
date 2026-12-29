namespace VerifiedXCore.Beacon
{
    /// <summary>
    /// One count of what the node's NFT asset folder holds, shared by every asset download, so downloads running at once
    /// cannot each spend the same room. A download takes bytes from it before it writes them and gives back what it does
    /// not keep. The folder is walked once and then again at most every <see cref="RecountEvery"/> (or, when a download
    /// is refused, every <see cref="RecountOnRefusalEvery"/>), so files written by other means (thumbnails, a shop's
    /// files) are counted too without walking the folder for each asset. Every file and folder is counted at what it
    /// occupies, not its length (<see cref="Occupied"/>), so empty and tiny files fill the bound as they fill the disk.
    /// The disk's free space above the floor is read into a headroom that every byte taken is spent from; it is read
    /// again at the start of each download, when a reservation would overspend it, and at least every
    /// <see cref="FreeCheckEvery"/> bytes taken, so no reservation is granted past the floor.
    /// </summary>
    internal static class AssetStorage
    {
        private static readonly object Gate = new();
        private static long _onDisk;            // the folder at its last count, plus downloads finished since
        private static long _inFlight;          // taken by downloads still being written
        private static long _written;           // of that, what is on the disk already
        private static DateTime _countedAt = DateTime.MinValue;
        private static long? _headroom;         // free space above the floor at its last reading, less what was taken since
        private static long _takenSinceFreeCheck;

        internal static TimeSpan RecountEvery = TimeSpan.FromMinutes(5);
        internal static TimeSpan RecountOnRefusalEvery = TimeSpan.FromSeconds(30);
        internal static long FreeCheckEvery = 8L * 1024 * 1024;

        /// <summary>The file system block a file's length is rounded up to.</summary>
        internal const long BlockBytes = 4096;

        /// <summary>
        /// The least a file or folder is counted at, whatever its length: its block, its entry in the file system, and its
        /// share of the file system's entries, which a disk has about one of for every 16 KiB it holds. A bound on bytes
        /// counted this way also bounds how many files and folders the asset folder holds.
        /// </summary>
        internal const long EntryBytes = 16 * 1024;

        /// <summary>What a file of <paramref name="length"/> bytes is counted at: its length in whole blocks, and at least one entry.</summary>
        internal static long Occupied(long length) =>
            Math.Max(EntryBytes, (Math.Max(length, 0) + BlockBytes - 1) / BlockBytes * BlockBytes);

        /// <summary>The disk's free space where the asset folder is. Replaceable for tests, so they do not depend on the live disk.</summary>
        internal static Func<string, long> FreeDiskBytes = folder => new DriveInfo(folder).AvailableFreeSpace;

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
            private long _folderTaken;
            private long _fileWritten;
            internal long Taken { get; private set; }

            internal Reservation(string assetsFolder) => _assetsFolder = assetsFolder;

            /// <summary>
            /// Takes room for the file's entry, and for its contract's folder when this download is to make it
            /// (<paramref name="makesFolder"/>), with the disk's free space read now; false, and nothing taken, when the
            /// folder bound or the disk leaves no room for them.
            /// </summary>
            internal bool TakeEntry(bool makesFolder)
            {
                lock (Gate) _headroom = null;
                var entries = makesFolder ? 2 * EntryBytes : EntryBytes;
                if (!TryTake(entries)) return false;
                if (makesFolder) { Taken -= EntryBytes; _folderTaken = EntryBytes; }
                return true;
            }

            /// <summary>The download made its contract's folder: the room taken for it stays counted, kept or not.</summary>
            internal void FolderMade()
            {
                lock (Gate)
                {
                    _inFlight -= _folderTaken;
                    _onDisk += _folderTaken;
                    _folderTaken = 0;
                }
            }

            /// <summary>Takes <paramref name="bytes"/> more for this download, or nothing and false when they do not fit.</summary>
            private bool TryTake(long bytes)
            {
                lock (Gate)
                {
                    if (DateTime.UtcNow - _countedAt > RecountEvery)
                        Recount(_assetsFolder);
                    if (!Fits(bytes) && DateTime.UtcNow - _countedAt > RecountOnRefusalEvery)
                    {
                        Recount(_assetsFolder);
                        _headroom = null;
                    }
                    if (!Fits(bytes))
                        return false;
                    Taken += bytes;
                    _inFlight += bytes;
                    _headroom -= bytes;
                    _takenSinceFreeCheck += bytes;
                    return true;
                }
            }

            /// <summary>Takes what a file of <paramref name="written"/> bytes occupies past what this download has taken already.</summary>
            internal bool Cover(long written) => Occupied(written) <= Taken || TryTake(Occupied(written) - Taken);

            /// <summary>The download's file has <paramref name="length"/> bytes on the disk now.</summary>
            internal void Wrote(long length)
            {
                lock (Gate)
                {
                    _written += length - _fileWritten;
                    _fileWritten = length;
                }
            }

            /// <summary>
            /// Whether <paramref name="bytes"/> more fit under the folder bound and within the free-disk headroom. When
            /// the headroom is read, the bytes running downloads have taken and not written yet are set against it: the
            /// disk's free space is without those written, which set against it too would stop a file at half the room.
            /// Read again in the middle of a download it only falls, so a disk that tells late what was written is not
            /// filled past the floor.
            /// </summary>
            private bool Fits(long bytes)
            {
                if (_onDisk + _inFlight + bytes > BeaconClient.MaxStoredAssetBytes)
                    return false;
                if (_headroom is not long left || left < bytes || _takenSinceFreeCheck >= FreeCheckEvery)
                {
                    var free = FreeDiskBytes(_assetsFolder) - BeaconClient.MinFreeDiskBytes - (_inFlight - _written);
                    _headroom = Math.Min(_headroom ?? free, free);
                    _takenSinceFreeCheck = 0;
                }
                return _headroom >= bytes;
            }

            /// <summary>The download kept a file of <paramref name="written"/> bytes: what it occupies stays counted, the rest goes back.</summary>
            internal void Keep(long written)
            {
                lock (Gate)
                {
                    if (_done) return;
                    _done = true;
                    _inFlight -= Taken + _folderTaken;
                    _written -= _fileWritten;
                    _onDisk += Occupied(written);
                }
            }

            public void Dispose()
            {
                lock (Gate)
                {
                    if (_done) return;
                    _done = true;
                    _inFlight -= Taken + _folderTaken;
                    _written -= _fileWritten;
                }
            }
        }

        /// <summary>
        /// What the folder holds now, every file and folder in it counted at what it occupies. The part of a running
        /// download already written is then counted twice (in the folder and in <see cref="_inFlight"/>) until the next
        /// count: the bound errs towards refusing.
        /// </summary>
        private static void Recount(string assetsFolder)
        {
            _onDisk = Counted(assetsFolder);
            _countedAt = DateTime.UtcNow;
        }

        /// <summary>What everything in <paramref name="assetsFolder"/> is counted at (<see cref="Occupied"/>; a folder at one entry).</summary>
        internal static long Counted(string assetsFolder)
        {
            long stored = 0;
            var everything = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = 0 };
            foreach (var entry in new DirectoryInfo(assetsFolder).EnumerateFileSystemInfos("*", everything))
                stored += entry is FileInfo file ? Occupied(file.Length) : EntryBytes;
            return stored;
        }
    }
}
