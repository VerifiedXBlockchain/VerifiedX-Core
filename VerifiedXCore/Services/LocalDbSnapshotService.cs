using LiteDB;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Services
{
    /// <summary>
    /// Cold snapshot: checkpoint LiteDB files while the main node has not opened them, then copy into
    /// <c>{databasePath}/snapshots/{timestamp}/</c>.
    /// </summary>
    /// <remarks>
    /// Excluded on purpose (keys, signing secrets, or shielded wallet material — do not add without a security review):
    /// <list type="bullet">
    /// <item><description><c>rsrvwaldata.db</c> / <c>rsrvhdwaldata.db</c> — <see cref="Models.Account"/>, <see cref="Models.HDWallet"/>, <see cref="Models.AccountKeystore"/>, <see cref="Models.ReserveAccount"/>.</description></item>
    /// <item><description><c>rsrvkeystore.db</c> — <see cref="Models.Keystore"/> (<c>PrivateKey</c>).</description></item>
    /// <item><description><c>rsrvbitcoin.db</c> — <see cref="Bitcoin.Models.BitcoinAccount"/> (<c>PrivateKey</c>, <c>WifKey</c>).</description></item>
    /// <item><description><c>DB_Privacy.db</c> — shielded pool / z-balance state (<see cref="Privacy.ShieldedWalletService"/>, etc.).</description></item>
    /// <item><description><c>rsrvvbtc.db</c> — includes <see cref="Bitcoin.FROST.Models.FrostValidatorKeyStore"/> (<c>KeyPackage</c> signing material).</description></item>
    /// <item><description><c>rsrvshares.db</c> — <see cref="Arbiter.Shares"/> (<c>Share</c> secret shares).</description></item>
    /// </list>
    /// </remarks>
    internal static class LocalDbSnapshotService
    {
        /// <summary>Non-sensitive chain / network files to checkpoint and copy (subset of <see cref="DbContext"/> files).</summary>
        private static readonly string[] ChainDatabaseFiles =
        {
            DbContext.RSRV_DB_NAME,
            DbContext.RSRV_DB_BLOCKCHAIN,
            DbContext.RSRV_DB_WSTATE_TREI,
            DbContext.RSRV_DB_ASTATE_TREI,
            DbContext.RSRV_DB_SCSTATE_TREI,
            DbContext.RSRV_DB_DECSHOPSTATE_TREI,
            DbContext.RSRV_DB_DST,
            DbContext.RSRV_DB_DNR,
            DbContext.RSRV_DB_TOPIC_TREI,
            DbContext.RSRV_DB_VOTE,
            DbContext.RSRV_DB_RESERVE,
            DbContext.RSRV_DB_TOKENIZED_WITHDRAWALS,
            DbContext.RSRV_DB_VBTC_WITHDRAWAL_REQUESTS,
            DbContext.RSRV_DB_BTC_ATTEST,
        };

        /// <summary>
        /// Why the files are not to be copied, or null. A run that was cut off can have left its last block half in the state. The settings say
        /// so to this node's own start, and a node started from the copy has none: it would take that state for whole. A folder without a
        /// record of a run is copied, as a start takes it for good too.
        /// </summary>
        private static string? NotToBeCopied(string dbDir)
        {
            var settings = Path.Combine(dbDir, DbContext.RSRV_DB_SETTINGS);
            if (!File.Exists(settings)) return null;
            try
            {
                using var db = new LiteDatabase(new ConnectionString { Filename = settings, Connection = ConnectionType.Direct, ReadOnly = false });
                return db.GetCollection<Settings>(DbContext.RSRV_SETTINGS).Query().FirstOrDefault()?.CorrectShutdown == false
                    ? "the last run of this node did not end in order, so its last block may be missing from part of the files" : null;
            }
            catch (Exception ex) { return $"how the last run of this node ended cannot be read ({ex.Message})"; }
        }

        internal static Task CreateChainSnapshotAsync()
        {
            var dbDir = GetPathUtility.GetDatabasePath().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (NotToBeCopied(dbDir) is { } reason)
            {
                LogUtility.Log($"Chain DB snapshot not made: {reason}", "LocalDbSnapshotService.CreateChainSnapshotAsync()");
                ConsoleWriterService.Output($"Chain DB snapshot NOT made: {reason}. This start checks the state. Once the node runs, stop it in order and ask for the snapshot again.");
                return Task.CompletedTask;
            }
            var stamp = DateTime.UtcNow.ToString("yyyyMMdd_HHmmss", System.Globalization.CultureInfo.InvariantCulture);
            var destDir = Path.Combine(dbDir, "snapshots", stamp);
            Directory.CreateDirectory(destDir);

            ConsoleWriterService.Output(
                $"Creating chain DB snapshot (wallet, keystore, Bitcoin, privacy, vBTC signing, and arbiter share DBs excluded) at:{Environment.NewLine}{destDir}");

            foreach (var relativeName in ChainDatabaseFiles)
            {
                var name = relativeName.TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                var srcMain = Path.Combine(dbDir, name);
                if (!File.Exists(srcMain))
                    continue;

                try
                {
                    using (var db = new LiteDatabase(new ConnectionString
                    {
                        Filename = srcMain,
                        Connection = ConnectionType.Direct,
                        ReadOnly = false
                    }))
                    {
                        db.Checkpoint();
                    }
                }
                catch (Exception ex)
                {
                    LogUtility.Log($"Snapshot checkpoint failed for {name}: {ex.Message}", "LocalDbSnapshotService.CreateChainSnapshotAsync()");
                    ConsoleWriterService.Output($"Warning: could not checkpoint {name} — {ex.Message}. Copying files as-is.");
                }

                CopySnapshotFile(srcMain, Path.Combine(destDir, name));

                var logPath = GetLiteDbLogPath(srcMain);
                if (File.Exists(logPath))
                    CopySnapshotFile(logPath, Path.Combine(destDir, Path.GetFileName(logPath)));
            }

            // The cancellations and votes are kept in the vBTC file, which is left out (it holds key shares): a node booted
            // from this snapshot rebuilds the withdrawal store from the chain first, which writes them back.
            var withdrawalStoreCopy = Path.Combine(destDir, DbContext.RSRV_DB_VBTC_WITHDRAWAL_REQUESTS);
            if (File.Exists(withdrawalStoreCopy))
            {
                try
                {
                    using (var copy = new LiteDatabase(new ConnectionString { Filename = withdrawalStoreCopy, Connection = ConnectionType.Direct, ReadOnly = false }))
                        Bitcoin.Services.VBTCWithdrawalStoreRebuildService.MarkUnfinishedIn(copy);
                    ConsoleWriterService.Output($"{DbContext.RSRV_DB_VBTC_WITHDRAWAL_REQUESTS}: withdrawal requests, cancellations and votes are rebuilt from the chain on the first boot from this snapshot.");
                }
                catch (Exception ex)
                {
                    // Without the mark a node booted from it would have no cancellations; without the file, no bridge
                    // locks. Neither is a snapshot to boot from: it is removed.
                    try { Directory.Delete(destDir, recursive: true); } catch { }
                    LogUtility.Log($"Chain DB snapshot abandoned: the withdrawal store copy could not be marked for rebuild ({ex.Message})", "LocalDbSnapshotService.CreateChainSnapshotAsync()");
                    ConsoleWriterService.Output($"Chain DB snapshot FAILED: could not mark {DbContext.RSRV_DB_VBTC_WITHDRAWAL_REQUESTS} for rebuild ({ex.Message}). Nothing was kept.");
                    return Task.CompletedTask;
                }
            }

            LogUtility.Log($"Chain DB snapshot completed: {destDir}", "LocalDbSnapshotService.CreateChainSnapshotAsync()");
            ConsoleWriterService.Output("Chain DB snapshot finished.");
            return Task.CompletedTask;
        }

        private static string GetLiteDbLogPath(string mainDbPath)
        {
            var dir = Path.GetDirectoryName(mainDbPath) ?? "";
            var baseName = Path.GetFileNameWithoutExtension(mainDbPath);
            return Path.Combine(dir, baseName + "-log.db");
        }

        private static void CopySnapshotFile(string source, string destination)
        {
            var destDir = Path.GetDirectoryName(destination);
            if (!string.IsNullOrEmpty(destDir))
                Directory.CreateDirectory(destDir);
            File.Copy(source, destination, overwrite: true);
        }
    }
}
