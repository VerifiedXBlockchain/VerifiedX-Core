using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Beacon
{
    /// <summary>
    /// What a beacon keeps on its disk. A file goes there as it comes, and the node holds nothing of an upload in memory beyond the
    /// piece it is writing.
    /// </summary>
    internal static class BeaconFiles
    {
        /// <summary>The longest upload, the form around the file included.</summary>
        internal const long LongestUpload = 152L * 1024 * 1024; // 150 MB
        /// <summary>The most an upload may hold beside its file, before it: a client sends the file alone.</summary>
        internal const int MostBesideTheFile = 16 * 1024;
        private const int LongestBoundary = 128, Piece = 16 * 1024, HeadersOfAPart = 512;

        /// <summary>Held where a file is found, or given its name, so that of two uploads of one file the first that is whole stays.</summary>
        private static readonly SemaphoreSlim OneAtATime = new(1, 1);
        /// <summary>Held while the disk is written to, which takes a thread for as long as the disk does: with many uploads on a slow disk the rest of the node has its threads.</summary>
        private static readonly SemaphoreSlim Writing = new(4, 4);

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
            if (File.Exists(path))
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

            var part = await StartAsync(path);
            try
            {
                await WriteAsync(file.FileStream!, part);
                await request.Body.DrainAsync(default); // a request cut off after its file is not taken either
                if (!await NameAsync(part, path)) return (StatusCodes.Status202Accepted, null);
            }
            finally { await TakeOffAsync(part); }

            // These two alone: the receiver may have asked for the file while it came in, which is in the same row.
            long received = TimeUtil.GetTime(), expires = TimeUtil.GetTimeForBeaconRelease();
            BeaconData.GetBeacon()?.UpdateManySafe(x => new BeaconData { AssetReceiveDate = received, AssetExpireDate = expires }, x => x.Id == row);
            return (StatusCodes.Status200OK, "File uploaded successfully!");
        }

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

        /// <summary>A new file in the contract's folder under a name of its own, which no row speaks of and nobody can ask for.</summary>
        private static async Task<string> StartAsync(string path)
        {
            var folder = Path.GetDirectoryName(path)!;
            await OneAtATime.WaitAsync();
            try
            {
                Directory.CreateDirectory(folder);
                var part = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".part");
                File.Create(part).Dispose();
                return part;
            }
            finally { OneAtATime.Release(); }
        }

        /// <summary>Writes a file as it comes. One that breaks off ends in the reader's own error.</summary>
        private static async Task WriteAsync(Stream from, string part)
        {
            var piece = new byte[Piece];
            await using var to = new FileStream(part, FileMode.Open, FileAccess.Write, FileShare.Read, bufferSize: 0, useAsync: true);
            for (int read; (read = await from.ReadAsync(piece)) > 0;)
            {
                await Writing.WaitAsync();
                try { await to.WriteAsync(piece.AsMemory(0, read)); }
                finally { Writing.Release(); }
            }
        }

        /// <summary>Gives a file that came whole its name. False when another upload brought the same file meanwhile: that one stays.</summary>
        private static async Task<bool> NameAsync(string part, string path)
        {
            await OneAtATime.WaitAsync();
            try
            {
                if (File.Exists(path)) return false;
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
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; } // in use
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
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}
