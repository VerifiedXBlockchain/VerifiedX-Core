using VerifiedXCore.Bitcoin.FROST.Models;

namespace VerifiedXCore.Bitcoin.FROST
{
    /// <summary>
    /// FROST Validator Server - Decentralized MPC coordination for vBTC V2
    /// Each vBTC validator runs this server to participate in DKG and signing ceremonies
    /// </summary>
    public class FrostServer
    {
        /// <summary>
        /// What this validator knew of the key ceremony starts before it stopped, and the places it kept. Whatever is wrong with them, it signs
        /// withdrawals and makes keys without them: they never keep the server from starting.
        /// </summary>
        internal static void RestoreKeyCeremonyStarts(long nowSeconds)
        {
            using var unit = VerifiedXCore.Data.DbBackgroundWork.Enter();       // it writes too, and no request it could be part of is served yet
            if (!unit.Entered) return;
            try
            {
                Models.FrostSessionStorage.RestoreDkgStarts(nowSeconds);
                Models.FrostSessionStorage.RestoreKeptDkgPlaces(nowSeconds);
            }
            catch (Exception ex) { VerifiedXCore.Utilities.ErrorLogUtility.LogError($"The key ceremony starts from before could not be restored: {ex.Message}", "FrostServer.RestoreKeyCeremonyStarts"); }
        }

        /// <summary>
        /// The look through all that this validator signed (<see cref="SignedRequestCarry.NoteSignedBeforeMarks"/>), on a thread of its own: with
        /// many records it takes seconds, and the validator's start does not wait for it. Whoever goes by the marks before it is done waits for it.
        /// </summary>
        internal static Task LookThroughSigningRecords() => Task.Run(() => VerifiedXCore.Data.DbBackgroundWork.Run(() =>
        {
            try { SignedRequestCarry.NoteSignedBeforeMarks(); }
            catch (Exception ex) { VerifiedXCore.Utilities.LogUtility.Log($"The signing records from before a rewind marked them are looked through later: {ex.Message}", "FrostServer.Start()"); }
        }));

        public static async Task Start()
        {
            try
            {
                if (Globals.IsFrostValidator)
                {
                    var builder = Host.CreateDefaultBuilder()
                    .ConfigureWebHostDefaults(webBuilder =>
                    {
                        webBuilder.UseKestrel(options => ConfigureKestrel(options, Globals.FrostValidatorPort, FrostConnectionLimits.Server))
                        .UseStartup<FrostStartup>()
                        .ConfigureLogging(loggingBuilder => loggingBuilder.ClearProviders());
                    });

                    // Signing records from here on are under exact spellings only (older ones may hide an overwritten one):
                    // stamped before the server takes a request.
                    VerifiedXCore.Bitcoin.Models.FrostSignedWithdrawalEvidence.EnsureExactSpellingSince();
                    // And what was signed on a chain an earlier version left is marked: from here on, so that few signings have to wait for it.
                    _ = LookThroughSigningRecords();
                    // The starts used before are known again, and the places kept for creations that paid taken again, before anybody else's start is.
                    RestoreKeyCeremonyStarts(VerifiedXCore.Utilities.TimeUtil.GetTime());
                    _ = builder.RunConsoleAsync();

                    // Pins live in memory; rebuild them from the durable signed evidence so a restart cannot
                    // let a new withdrawal spend the coins of a signed transaction that is still out there.
                    try { FrostStartup.RestorePinsFromEvidence(); }
                    catch (Exception ex) { Console.WriteLine($"[FROST] Pin restore error: {ex.Message}"); }

                    // FIND-0013 Fix: Start periodic session cleanup background task
                    _ = Task.Run(async () => await SessionCleanupLoop());

                    // Start FROST key backup background services
                    _ = Task.Run(async () => await VerifiedXCore.Bitcoin.Services.FrostKeyBackupService.PeriodicRebroadcastLoop());
                    _ = Task.Run(async () => await VerifiedXCore.Bitcoin.Services.FrostKeyBackupService.StaleBackupCleanupLoop());
                    _ = Task.Run(async () => await VerifiedXCore.Bitcoin.Services.FrostKeyBackupService.SendBackupsOnceVaultsAreOnChainLoop());

                    // Auto-recovery: once this validator is active, restore from peers any share it does not hold
                    // (see AutoRecoverFrostKeysIfNeeded). Delayed to allow validator registry sync to complete.
                    _ = Task.Run(async () => await AutoRecoverFrostKeysIfNeeded());
                    
                    Console.WriteLine($"FROST Validator Server started on port {Globals.FrostValidatorPort}");
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"FROST Server Error: {ex}");
            }
        }

        /// <summary>
        /// The server's listener and limits: plain HTTP on <paramref name="port"/>, where a connection is admitted by
        /// <paramref name="connectionLimits"/> before anything is read from it.
        /// </summary>
        internal static void ConfigureKestrel(Microsoft.AspNetCore.Server.Kestrel.Core.KestrelServerOptions options, int port, FrostConnectionLimits connectionLimits)
        {
            // Every route reads its body before it can tell who sent it: with Kestrel's defaults (30 MB a
            // body, no connection limit) a few hundred trickled bodies held gigabytes of a validator's
            // memory (fifth review, round 17). The largest honest body, a Round 2 commitment set at the
            // 200-participant cap, is about 2 MB (6.4 MB at the commitment size limit). This is the limit for
            // any body; what one route takes, and how much is held at once, is FrostRequestBodyLimits' decision.
            options.Limits.MaxRequestBodySize = FrostRequestBodyLimits.LargestBodyBytes;
            // A connection is kept while it is serving a request (FrostConnectionLimits), so a request has to arrive at
            // a real pace to count as one: the largest honest body takes under seven minutes at this rate, and
            // validators send it in seconds.
            options.Limits.MinRequestBodyDataRate = new Microsoft.AspNetCore.Server.Kestrel.Core.MinDataRate(
                bytesPerSecond: FrostConnectionLimits.MinRequestBodyBytesPerSecond, gracePeriod: TimeSpan.FromSeconds(FrostConnectionLimits.IdleSecondsBeforeMakingRoom));
            // Who may hold how many connections is FrostConnectionLimits' decision.
            // Kestrel's own ceiling is set above those limits, so it never decides before them.
            options.Limits.MaxConcurrentConnections = FrostConnectionLimits.ServerTotal;
            P2P.ConnectionEnd.LimitFromTheStart(options);
            // HTTP/1.1 only: a connection then carries one request at a time, so the limits on connections are also
            // limits on requests and on the bodies being read. Validators reach each other over HTTP/1.1, on this port
            // only: no node or tool asks the FROST server over TLS, so it opens no TLS listener.
            options.ListenAnyIP(port, listenOption =>
            {
                listenOption.Protocols = Microsoft.AspNetCore.Server.Kestrel.Core.HttpProtocols.Http1;
                listenOption.Use(connectionLimits.Guard);
            });
        }

        /// <summary>Before the first check: time for DB_vBTC, the FROST HTTP server and the validator registry to be ready.</summary>
        internal static TimeSpan AutoRecoveryFirstDelay = TimeSpan.FromMinutes(2);
        /// <summary>Between checks while this validator is not yet active (its REGISTER not yet in a block): no peer is asked.</summary>
        internal static TimeSpan AutoRecoveryInactivePoll = TimeSpan.FromMinutes(2);
        /// <summary>After a round that asked the peers, the wait before the next one: doubled after each round, up to the most.</summary>
        internal static TimeSpan AutoRecoveryFirstRetry = TimeSpan.FromMinutes(10);
        internal static TimeSpan AutoRecoveryMaxRetry = TimeSpan.FromHours(6);
        /// <summary>Rounds in a row that restore nothing new, with some peer not answering, after which it stops asking (about 17 hours).</summary>
        internal const int AutoRecoveryRoundsWithoutNews = 8;

        /// <summary>
        /// Automatic FROST key recovery. While this validator is not active (peers serve backups only to active
        /// validators, so a rebuilt validator waits for its REGISTER) it checks locally and asks no one. Once active it
        /// asks its peers and restores every share it does not hold (a share it holds is left as it is), and asks again,
        /// at most once per <see cref="AutoRecoveryFirstRetry"/> doubling to <see cref="AutoRecoveryMaxRetry"/>, until a
        /// round in which every peer answered restores nothing new and leaves no copy unconfirmed (its vault may come on
        /// chain, and the key's other holders answer, later), or <see cref="AutoRecoveryRoundsWithoutNews"/> rounds
        /// in a row restore nothing new (a peer that never answers does not keep it asking for ever).
        /// </summary>
        internal static async Task AutoRecoverFrostKeysIfNeeded()
        {
            try
            {
                // Wait for chain sync and validator registry to populate
                await Task.Delay(AutoRecoveryFirstDelay);

                // As a key holder: a holder that has stopped validating still recovers and backs up its shares.
                // What fails here (a read of the stores can) does not keep the shares it lacks from being asked for below.
                try
                {
                    var me = FrostHolderIdentity.Current;
                    var localKeys = !Globals.IsFrostValidator || string.IsNullOrEmpty(me) ? new() : FrostValidatorKeyStore.GetAllKeyPackages();
                    if (localKeys.Count > 0)
                    {
                        // Has local keys: make sure peers have copies of them.
                        Console.WriteLine($"[FROST Backup] Auto-check: {localKeys.Count} local key package(s) found. Starting retroactive backup broadcast.");
                        var validators = UnlistedSeats.WithListed();
                        if (validators != null && validators.Count > 1)
                        {
                            await VerifiedXCore.Bitcoin.Services.FrostKeyBackupService.BroadcastAllExistingBackups(
                                me, validators);
                        }
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[FROST Backup] Auto-check error: {ex.Message}");
                }

                var retry = AutoRecoveryFirstRetry;
                var roundsWithoutNews = 0;
                while (Globals.IsFrostValidator)
                {
                    try
                    {
                        var me = FrostHolderIdentity.Current;
                        if (string.IsNullOrEmpty(me))
                            return;

                        var activeValidators = UnlistedSeats.WithListed();
                        if (activeValidators == null || (!activeValidators.Any(v => v.ValidatorAddress == me) && !FrostHolderIdentity.HoldsLiveKey(me)))
                        {
                            // Not active yet: peers would refuse. Checked again soon, without asking anyone.
                            await Task.Delay(AutoRecoveryInactivePoll);
                            continue;
                        }

                        var result = await VerifiedXCore.Bitcoin.Services.FrostKeyBackupService.RecoverKeysFromPeersWithRetry(
                            me, activeValidators, onlyMissing: true);
                        if (result.Restored > 0)
                            Console.WriteLine($"[FROST Backup] Auto-recovery: Successfully recovered {result.Restored} FROST key package(s) from peers!");
                        roundsWithoutNews = result.Restored > 0 ? 0 : roundsWithoutNews + 1;
                        var everyPeerAnswered = result.PeersFailed == 0 && result.PeersIncomplete.Count == 0;
                        if (result.Restored == 0 && ((everyPeerAnswered && result.Unconfirmed.Count == 0) || roundsWithoutNews >= AutoRecoveryRoundsWithoutNews))
                        {
                            if (FrostValidatorKeyStore.GetAllKeyPackages().Count == 0)
                                Console.WriteLine("[FROST Backup] Auto-recovery: No backups found on any peer. Keys may need to be regenerated via new DKG ceremonies.");
                            if (!everyPeerAnswered)
                                Console.WriteLine($"[FROST Backup] Auto-recovery: {result.PeersFailed} peer(s) still not answering after {roundsWithoutNews} rounds; stopping. Manual recovery can be run at any time.");
                            if (result.Unconfirmed.Count > 0)
                                Console.WriteLine($"[FROST Backup] Auto-recovery: {result.Unconfirmed.Count} backup(s) could not be checked after {roundsWithoutNews} rounds and are not restored; the peers keep them. Manual recovery can be run at any time.");
                            return; // nothing it holds for this validator is missing here, or no peer that answers has more
                        }
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"[FROST Backup] Auto-recovery error: {ex.Message}");
                    }

                    await Task.Delay(retry);
                    retry = TimeSpan.FromTicks(Math.Min(retry.Ticks * 2, AutoRecoveryMaxRetry.Ticks));
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FROST Backup] Auto-recovery error: {ex.Message}");
            }
        }

        /// <summary>
        /// FIND-0013 Fix: Background cleanup loop that periodically removes expired sessions
        /// Runs every 5 minutes to prevent unbounded in-memory session growth.
        /// Also reconciles FIND-028 contract pins against the Bitcoin chain: without this, a pin
        /// was only ever re-checked when a NEW withdrawal got blocked on it, so a validator whose
        /// Electrum lookups failed at that one moment held the pin indefinitely — even after the
        /// pinned tx had confirmed on-chain.
        /// </summary>
        private static async Task SessionCleanupLoop()
        {
            while (true)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromMinutes(5));
                    FrostSessionStorage.CleanupOldSessions();
                    FrostSessionStorage.DropKeyCeremonyStartsPastTheirTime(VerifiedXCore.Utilities.TimeUtil.GetTime());
                    VerifiedXCore.Bitcoin.Services.FrostWithdrawalSigningTracker.CleanupExpiredRecords();
                    FrostStartup.PruneReclaimCache(VerifiedXCore.Utilities.TimeUtil.GetTime());

                    // Pin reconciler: zero Electrum load when no pins are outstanding (the common case).
                    foreach (var scUID in VerifiedXCore.Bitcoin.Services.FrostWithdrawalSigningTracker.GetAllContractPins().Select(p => p.ScUID).Distinct())
                    {
                        try
                        {
                            await FrostStartup.TryReleaseContractPinIfObservedOnChain(scUID);
                        }
                        catch (Exception ex)
                        {
                            Console.WriteLine($"[FROST] Pin reconcile error for {scUID}: {ex.Message}");
                        }
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[FROST] Session cleanup error: {ex.Message}");
                }
            }
        }
    }
}
