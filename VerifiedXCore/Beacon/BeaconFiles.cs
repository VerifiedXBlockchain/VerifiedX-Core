using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Beacon
{
    /// <summary>
    /// What a beacon keeps on its disk. A file goes there as it comes, and the node holds nothing of an upload in memory beyond the
    /// piece it is writing. A file nobody can ask for any more is taken off, and the node keeps the room it needs itself.
    /// </summary>
    internal static class BeaconFiles
    {
        /// <summary>The longest upload, the form around the file included.</summary>
        internal const long LongestUpload = 152L * 1024 * 1024; // 150 MB
        /// <summary>The most an upload may hold beside its file, before it: a client sends the file alone.</summary>
        internal const int MostBesideTheFile = 16 * 1024;
        private const int LongestBoundary = 128, Piece = 16 * 1024, HeadersOfAPart = 512;

        /// <summary>The free space uploads leave on the beacon's disk: the node saves its blocks there too.</summary>
        internal const long MinFreeDiskBytes = 5L * 1024 * 1024 * 1024;
        /// <summary>The most files kept. Each takes an entry of the file system, however short it is, and a disk has about one for every 16 KB. (Tests lower it.)</summary>
        internal static int MostFiles = 1_000_000;
        /// <summary>A file no row speaks of stays this long: it may still be coming in, or have been sent again just now.</summary>
        internal static readonly TimeSpan KeptUnnamed = TimeSpan.FromHours(1);

        /// <summary>Held where a file is found, given its name or taken off, so that none is taken off between the first and the last.</summary>
        private static readonly SemaphoreSlim OneAtATime = new(1, 1);
        /// <summary>Held while the disk is asked or written to, which takes a thread for as long as the disk does: with many uploads on a slow disk the rest of the node has its threads.</summary>
        private static readonly SemaphoreSlim Writing = new(4, 4);
        private static int _files; // at the last round, and what came and went since
        /// <summary>The folders a running round has counted, or that are new since it began, and the files in them: what comes and goes there changes both numbers.</summary>
        private static HashSet<string>? _counted;
        private static int _inCounted;
        private static readonly object Room = new();
        private static long _beingWritten;

        private static readonly StringComparer OnDisk = OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

        /// <summary>Takes one upload of an address that has announced files of the contract: the status to answer, and what to say.</summary>
        internal static async Task<(int Status, string? Said)> TakeAsync(HttpRequest request, string? ipAddress, string scUID)
        {
            if (await FileOfAsync(request) is not { } file)
                return (StatusCodes.Status400BadRequest, "No file was uploaded.");
            // NEW-03: the multipart file name and the route UID were concatenated onto the beacon folder
            // unchecked ("../../x" wrote anywhere). Resolve inside the contract's folder or refuse.
            if (!BeaconPaths.TryResolve(BeaconStartup.SaveArea, scUID, file.FileName, out var path))
                return (StatusCodes.Status400BadRequest, "Invalid file name.");
            if (!BeaconPaths.ExtensionAllowed(file.FileName))
                return (StatusCodes.Status403Forbidden, "No file was uploaded. Extension was found in auto reject list.");
            var row = AnnouncedAs(ipAddress, scUID, file.FileName);
            if (await IsHereAsync(path, sentAgain: row != null))
            {
                // Read to its end, or a sender on a slow line is cut off and takes the file for not sent.
                await file.Section.Body.DrainAsync(default);
                await request.Body.DrainAsync(default);
                return (StatusCodes.Status202Accepted, null);
            }
            // NEW-03 (follow-up): the registration must be for THIS contract (the route's UID); an asset
            // registered under one's own contract could be planted in another contract's folder.
            if (row == null)
                return (StatusCodes.Status403Forbidden, "No upload is registered for this asset.");

            var part = await StartAsync(path, request.ContentLength ?? 0);
            if (part == null) return NoRoom();
            try
            {
                if (!await WriteAsync(file.FileStream!, part)) return NoRoom();
                await request.Body.DrainAsync(default); // a request cut off after its file is not taken either
                if (!await NameAsync(part, path)) return (StatusCodes.Status202Accepted, null);
            }
            finally { await TakeOffAsync(part); }

            // These two alone: the receiver may have asked for the file while it came in, which is in the same row.
            long received = TimeUtil.GetTime(), expires = TimeUtil.GetTimeForBeaconRelease();
            BeaconData.GetBeacon()?.UpdateManySafe(x => new BeaconData { AssetReceiveDate = received, AssetExpireDate = expires }, x => x.Id == row);
            return (StatusCodes.Status200OK, "File uploaded successfully!");
        }

        private static (int, string?) NoRoom()
        {
            var now = TimeUtil.GetTime();
            if (now - Interlocked.Read(ref _saidFull) >= 600)
            {
                Interlocked.Exchange(ref _saidFull, now);
                LogUtility.Log($"The beacon refuses files: it leaves {MinFreeDiskBytes / (1024 * 1024 * 1024)} GB of its disk free and keeps at most {MostFiles} files.", "BeaconFiles.TakeAsync()");
            }
            return (StatusCodes.Status507InsufficientStorage, "This beacon has no room for the file now.");
        }
        private static long _saidFull;

        /// <summary>The first file of a form sent in parts. Null when there is none, or more before it than <see cref="MostBesideTheFile"/>.</summary>
        private static async Task<FileMultipartSection?> FileOfAsync(HttpRequest request)
        {
            if (!MediaTypeHeaderValue.TryParse(request.ContentType, out var type) || !type.MediaType.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase))
                return null;
            var boundary = HeaderUtilities.RemoveQuotes(type.Boundary).Value;
            if (string.IsNullOrEmpty(boundary) || boundary.Length > LongestBoundary) return null;
            var parts = new MultipartReader(boundary, request.Body, Piece);
            var passed = new byte[1024];
            for (var left = MostBesideTheFile; await parts.ReadNextSectionAsync() is { } part;)
            {
                if (part.AsFileSection() is { } file) return file;
                left -= HeadersOfAPart;
                for (int read; left >= 0 && (read = await part.Body.ReadAsync(passed)) > 0;) left -= read;
                if (left < 0) return null;
            }
            return null;
        }

        /// <summary>The row under which an address has announced a file of a contract. (The rows themselves are not held while the file comes in: a contract may have thousands.)</summary>
        private static int? AnnouncedAs(string? ipAddress, string scUID, string assetName) =>
            BeaconData.AnnouncedFrom(ipAddress!, scUID).FirstOrDefault(x => x.AssetName == assetName)?.Id;

        private static async Task<bool> IsHereAsync(string path, bool sentAgain)
        {
            await OneAtATime.WaitAsync();
            try { return IsHere(path, sentAgain); }
            finally { OneAtATime.Release(); }
        }

        /// <summary>Whether a file is here already. One that is sent again, by an address with a row for it, stays for as long as a new one would.</summary>
        private static bool IsHere(string path, bool sentAgain)
        {
            if (!File.Exists(path)) return false;
            try { if (sentAgain) File.SetLastWriteTimeUtc(path, DateTime.UtcNow); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // being read (Windows), or another user's: it is here all the same
            return true;
        }

        /// <summary>A new file in the contract's folder under a name of its own, which no row speaks of and nobody can ask for. Null when there is no room.</summary>
        private static async Task<string?> StartAsync(string path, long announced)
        {
            Directory.CreateDirectory(BeaconStartup.SaveArea);
            await Writing.WaitAsync();
            try { if (!HasRoom(announced)) return null; }
            finally { Writing.Release(); }
            var folder = Path.GetDirectoryName(path)!;
            await OneAtATime.WaitAsync();
            try
            {
                if (_files >= MostFiles) return null;
                if (!Directory.Exists(folder)) _counted?.Add(Path.GetFileName(folder)); // the round may not come by it
                Directory.CreateDirectory(folder);
                var part = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".part");
                File.Create(part).Dispose();
                Count(part, 1);
                return part;
            }
            finally { OneAtATime.Release(); }
        }

        /// <summary>Counts a file that came or went. <see cref="OneAtATime"/> is held.</summary>
        private static void Count(string path, int files)
        {
            _files += files;
            if (_counted?.Contains(Path.GetFileName(Path.GetDirectoryName(path)!)) == true) _inCounted += files;
        }

        /// <summary>Writes a file as it comes; false once the disk has no room for the next piece. A file that breaks off ends in the reader's own error.</summary>
        private static async Task<bool> WriteAsync(Stream from, string part)
        {
            var piece = new byte[Piece];
            await using var to = new FileStream(part, FileMode.Open, FileAccess.Write, FileShare.Read, bufferSize: 0, useAsync: true); // no buffer: what is written is off the free space
            for (int read; (read = await from.ReadAsync(piece)) > 0;)
            {
                await Writing.WaitAsync();
                try
                {
                    lock (Room)
                    {
                        if (!HasRoom(read)) return false;
                        _beingWritten += read;
                    }
                    try { await to.WriteAsync(piece.AsMemory(0, read)); }
                    finally { lock (Room) _beingWritten -= read; }
                }
                finally { Writing.Release(); }
            }
            return true;
        }

        /// <summary>Whether the disk keeps <see cref="MinFreeDiskBytes"/> with so many more bytes on it, and with what other uploads are writing at this moment.</summary>
        private static bool HasRoom(long bytes)
        {
            lock (Room) return AssetStorage.FreeDiskBytes(BeaconStartup.SaveArea) - _beingWritten - bytes >= MinFreeDiskBytes;
        }

        /// <summary>Gives a file that came whole its name. False when another upload brought the same file meanwhile: that one stays.</summary>
        private static async Task<bool> NameAsync(string part, string path)
        {
            await OneAtATime.WaitAsync();
            try
            {
                if (IsHere(path, sentAgain: true)) return false;
                File.Move(part, path);
                return true;
            }
            finally { OneAtATime.Release(); }
        }

        private static bool Delete(string path)
        {
            try
            {
                if (!File.Exists(path)) return false;
                File.Delete(path);
                Count(path, -1);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; } // in use: the next round takes it off
        }

        /// <summary>Takes off what is left of an upload that brought nothing, and its folder with it when there is nothing else in it.</summary>
        private static async Task TakeOffAsync(string part)
        {
            await OneAtATime.WaitAsync();
            try { if (Delete(part)) DeleteIfEmpty(new DirectoryInfo(Path.GetDirectoryName(part)!)); }
            finally { OneAtATime.Release(); }
        }

        private static void DeleteIfEmpty(DirectoryInfo folder)
        {
            try { if (!folder.EnumerateFileSystemInfos().Any()) folder.Delete(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // the next round tries again
        }

        /// <summary>Takes off the file of a row that is done, unless another row still speaks of it.</summary>
        internal static async Task DoneWithAsync(string scUID, string assetName)
        {
            if (!BeaconPaths.TryResolve(BeaconStartup.SaveArea, scUID, assetName, out var path)) return;
            await OneAtATime.WaitAsync();
            try
            {
                if (NamedIn(Path.GetFileName(Path.GetDirectoryName(path)!))?.Contains(assetName) == false) Delete(path);
            }
            finally { OneAtATime.Release(); }
        }

        /// <summary>
        /// Takes off every file in the contracts' folders that no row speaks of, for <see cref="KeptUnnamed"/> now: of rows that
        /// have expired or are done, of uploads that broke off with the node. An upload waits no longer than it takes to count one folder.
        /// </summary>
        internal static async Task TakeOffUnnamedAsync()
        {
            await OneAtATime.WaitAsync();
            try { (_counted, _inCounted) = (new(OnDisk), 0); }
            finally { OneAtATime.Release(); }
            bool all = false, read = true;
            try
            {
                foreach (var folder in new DirectoryInfo(BeaconStartup.SaveArea).EnumerateDirectories().Where(d => NFTAssetFileUtility.IsSafeScUidFolder(d.Name)))
                {
                    if (NamedIn(folder.Name) is not { } named) return; // the store cannot be read: nothing is known of any file
                    try { await TakeOffUnnamedAsync(folder, named); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        ErrorLogUtility.LogError(ex.ToString(), "BeaconFiles.TakeOffUnnamedAsync()"); // this folder cannot be read, the others can
                        read = false;
                    }
                }
                all = true;
            }
            finally
            {
                await OneAtATime.WaitAsync();
                if (all) _files = read ? _inCounted : Math.Max(_files, _inCounted); // the files of a folder that cannot be read are in the first alone, if they were ever counted
                _counted = null;
                OneAtATime.Release();
            }
        }

        private static async Task TakeOffUnnamedAsync(DirectoryInfo folder, HashSet<string> named)
        {
            foreach (var file in folder.EnumerateFiles())
            {
                if (named.Contains(file.Name) || !IsOld(file.FullName)) continue;
                await OneAtATime.WaitAsync();
                try { if (IsOld(file.FullName)) Delete(file.FullName); } // looked at again: one sent again since the rows were read is new again (IsHere)
                finally { OneAtATime.Release(); }
            }
            await OneAtATime.WaitAsync();
            try
            {
                if (!_counted!.Contains(folder.Name))
                {
                    _inCounted += Directory.EnumerateFiles(folder.FullName).Count(); // at one moment, or one that comes or goes meanwhile is counted twice or not at all
                    _counted.Add(folder.Name);
                }
                DeleteIfEmpty(folder);
            }
            finally { OneAtATime.Release(); }
        }

        private static bool IsOld(string path) => DateTime.UtcNow - File.GetLastWriteTimeUtc(path) > KeptUnnamed;

        /// <summary>The names of the files rows speak of in a contract's folder. Null when the rows cannot be read.</summary>
        private static HashSet<string>? NamedIn(string folder) => BeaconData.GetBeacon() is not { } rows ? null
            : BeaconData.InFolder(rows, folder).Where(x => OnDisk.Equals(x.Folder, folder)).Select(x => x.AssetName).ToHashSet(OnDisk);
    }
}
