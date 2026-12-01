using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using VerifiedXCore.Bitcoin.FROST.Models;

namespace VerifiedXCore.Bitcoin.FROST
{
    /// <summary>
    /// FROST Validator Server - Decentralized MPC coordination for vBTC V2
    /// Each vBTC validator runs this server to participate in DKG and signing ceremonies
    /// </summary>
    public class FrostServer
    {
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

                    // Auto-recovery: if this validator has no local FROST keys but is registered active,
                    // attempt to recover from peers. Delayed to allow validator registry sync to complete.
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
        /// The server's listeners and limits: plain HTTP on <paramref name="port"/>, HTTPS on the port after it, and on
        /// both a connection is admitted by <paramref name="connectionLimits"/> before anything is read from it.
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
            // Who may hold how many connections is FrostConnectionLimits' decision, over both listeners together.
            // Kestrel's own ceiling is set above those limits, so it never decides before them.
            options.Limits.MaxConcurrentConnections = FrostConnectionLimits.ServerTotal;
            // HTTP/1.1 only, on both listeners: a connection then carries one request at a time, so the limits on
            // connections are also limits on requests and on the bodies being read. Validators reach each other
            // over HTTP/1.1.
            options.ListenAnyIP(port + 1, listenOption =>
            {
                listenOption.Protocols = Microsoft.AspNetCore.Server.Kestrel.Core.HttpProtocols.Http1;
                listenOption.Use(connectionLimits.Guard);
                listenOption.UseHttps(GetSelfSignedCertificate());
            });
            options.ListenAnyIP(port, listenOption =>
            {
                listenOption.Protocols = Microsoft.AspNetCore.Server.Kestrel.Core.HttpProtocols.Http1;
                listenOption.Use(connectionLimits.Guard);
            });
        }

        /// <summary>
        /// Automatic FROST key recovery: if this validator has no local key packages but
        /// is registered as an active vBTC validator, attempt recovery from peers.
        /// Delayed 2 minutes to ensure DB_vBTC is initialized, the FROST HTTP server is running,
        /// and the validator registry has had time to sync from blockchain data.
        /// </summary>
        private static async Task AutoRecoverFrostKeysIfNeeded()
        {
            try
            {
                // Wait for chain sync and validator registry to populate
                await Task.Delay(TimeSpan.FromMinutes(2));

                if (!Globals.IsFrostValidator || string.IsNullOrEmpty(Globals.ValidatorAddress))
                    return;

                var localKeys = FrostValidatorKeyStore.GetAllKeyPackages();
                if (localKeys.Count > 0)
                {
                    // Has local keys — no recovery needed. Trigger retroactive broadcast instead
                    // to ensure peers have copies.
                    Console.WriteLine($"[FROST Backup] Auto-check: {localKeys.Count} local key package(s) found. Starting retroactive backup broadcast.");
                    var validators = VerifiedXCore.Bitcoin.Services.VBTCValidatorRegistry.GetActiveValidators();
                    if (validators != null && validators.Count > 1)
                    {
                        await VerifiedXCore.Bitcoin.Services.FrostKeyBackupService.BroadcastAllExistingBackups(
                            Globals.ValidatorAddress, validators);
                    }
                    return;
                }

                // No local keys — check if we're a registered active validator
                var activeValidators = VerifiedXCore.Bitcoin.Services.VBTCValidatorRegistry.GetActiveValidators();
                if (activeValidators == null || activeValidators.Count == 0)
                    return;

                var isActiveValidator = activeValidators.Any(v => v.ValidatorAddress == Globals.ValidatorAddress);
                if (!isActiveValidator)
                    return;

                Console.WriteLine("[FROST Backup] Auto-recovery: No local FROST key packages found but this is an active validator. Attempting peer recovery...");
                var recoveredCount = (await VerifiedXCore.Bitcoin.Services.FrostKeyBackupService.RecoverKeysFromPeersWithRetry(
                    Globals.ValidatorAddress, activeValidators)).Restored;

                if (recoveredCount > 0)
                    Console.WriteLine($"[FROST Backup] Auto-recovery: Successfully recovered {recoveredCount} FROST key package(s) from peers!");
                else
                    Console.WriteLine("[FROST Backup] Auto-recovery: No backups found on any peer. Keys may need to be regenerated via new DKG ceremonies.");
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

        #region Self Signed Cert (Optional - for HTTPS)
        private static X509Certificate2 GetSelfSignedCertificate()
        {
            var password = Guid.NewGuid().ToString();
            var commonName = "FROSTValidatorCert";
            var rsaKeySize = 2048;
            var years = 100;
            var hashAlgorithm = HashAlgorithmName.SHA256;

            using (var rsa = RSA.Create(rsaKeySize))
            {
                var request = new CertificateRequest($"cn={commonName}", rsa, hashAlgorithm, RSASignaturePadding.Pkcs1);

                request.CertificateExtensions.Add(
                  new X509KeyUsageExtension(X509KeyUsageFlags.DataEncipherment | X509KeyUsageFlags.KeyEncipherment | X509KeyUsageFlags.DigitalSignature, false)
                );
                request.CertificateExtensions.Add(
                  new X509EnhancedKeyUsageExtension(
                    new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false)
                );

                var certificate = request.CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddYears(years));
                if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                    certificate.FriendlyName = commonName;

                return new X509Certificate2(certificate.Export(X509ContentType.Pfx, password), password, X509KeyStorageFlags.MachineKeySet);
            }
        }
        #endregion
    }
}
