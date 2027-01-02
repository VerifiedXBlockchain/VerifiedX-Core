using LiteDB;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Newtonsoft.Json;
using VerifiedXCore.Beacon;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.EllipticCurve;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.P2P;
using VerifiedXCore.Utilities;
using Spectre.Console;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Numerics;
using System.Security.Principal;
using System.Text;

namespace VerifiedXCore.Services
{
    public class ValidatorService
    {
        static SemaphoreSlim ValidatorMonitorServiceLock = new SemaphoreSlim(1, 1);
        static SemaphoreSlim ValidatorCountServiceLock = new SemaphoreSlim(1, 1);
        static bool _processExitCasterDepartureRegistered;

        /// <summary>
        /// The validator port's Kestrel: its listener and connection limits (<see cref="P2PConnectionLimits.ConfigureValidatorKestrel"/>),
        /// request limits and timeouts.
        /// </summary>
        internal static void ConfigureValidatorPort(Microsoft.AspNetCore.Server.Kestrel.Core.KestrelServerOptions options, int port, P2PConnectionLimits limits)
        {
            options.Limits.MaxRequestBodySize = 10 * 1024 * 1024; // 10MB
            options.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(30);

            // Configure connection timeouts
            options.Limits.KeepAliveTimeout = TimeSpan.FromMinutes(2);

            // Configure backpressure
            options.Limits.MinRequestBodyDataRate = null;
            options.Limits.MinResponseDataRate = null;

            P2PConnectionLimits.ConfigureValidatorKestrel(options, port, limits);
        }

        public static async Task StartValidatorServer()
        {
            try
            {
                string url = "http://*:" + Globals.ValPort;

                if (!string.IsNullOrEmpty(Globals.ValidatorAddress))
                {
                    var builder = Host.CreateDefaultBuilder()
                    .ConfigureWebHostDefaults(webBuilder =>
                    {
                        webBuilder.UseKestrel(options => ConfigureValidatorPort(options, Globals.ValPort, P2PConnectionLimits.ValidatorPort))
                        .UseStartup<StartupP2PValidator>()
                        .UseUrls(url)
                        .ConfigureLogging(loggingBuilder =>
                        {
                            loggingBuilder.ClearProviders();
                        });
                        
                    });

                    _ = builder.RunConsoleAsync();

                    //var app = builder.Build();
                    //_ = app.RunAsync();

                    //await Task.Delay(-1);
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine(ex.ToString());
            }
        }

        /// <summary>
        /// The validator API listens on every interface. A block is built from at most 1 MB of transactions and no other
        /// request to it comes near that, so a body over 5 MB is refused before it is read. The thread pool has a thread at once for each
        /// request that has its turn (RequestTurns), beside those it has for this node's own work. A connection is admitted by
        /// <paramref name="connectionLimits"/> before anything is read from it, and kept while it serves a request, so a body has
        /// to arrive at a real pace, as on the FROST port (FrostServer.ConfigureKestrel).
        /// </summary>
        internal static void CasterApiKestrel(Microsoft.AspNetCore.Server.Kestrel.Core.KestrelServerOptions options, int port, FrostConnectionLimits connectionLimits)
        {
            connectionLimits.Listen(options, port);
            options.Limits.MaxRequestBodySize = 5 * 1024 * 1024;
            options.Limits.MinRequestBodyDataRate = new Microsoft.AspNetCore.Server.Kestrel.Core.MinDataRate(
                bytesPerSecond: FrostConnectionLimits.MinRequestBodyBytesPerSecond, gracePeriod: TimeSpan.FromSeconds(FrostConnectionLimits.IdleSecondsBeforeMakingRoom));
            Trillium.ContractRequestReads.Threads(Utilities.RequestTurns.Places);
        }

        public static async Task StartCasterAPIServer()
        {
            try
            {
                string url = "http://*:" + Globals.ValAPIPort; //if have issues on linux use 0.0.0.0 and not *

                if (!string.IsNullOrEmpty(Globals.ValidatorAddress))
                {
                    var builder = Host.CreateDefaultBuilder()
                    .ConfigureWebHostDefaults(webBuilder =>
                    {
                        webBuilder.UseKestrel(options => CasterApiKestrel(options, Globals.ValAPIPort, FrostConnectionLimits.CasterApi))
                        .UseStartup<StartupP2PCaster>()
                        .UseUrls(url)
                        .ConfigureLogging(loggingBuilder =>
                        {
                            loggingBuilder.AddSimpleConsole();
                        });

                    });

                    _ = builder.RunConsoleAsync();

                    //var app = builder.Build();
                    //_ = app.RunAsync();

                    //await Task.Delay(-1);
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine(ex.ToString());
            }
        }

        public static async Task StartupValidatorProcess()
        {
            if (!string.IsNullOrEmpty(Globals.ValidatorAddress))
            {
                LogUtility.Log("VALIDATOR-STARTUP: Waiting for chain sync before starting validator process...", "ValidatorService.StartupValidatorProcess");
                var syncWaitLogged = false;
                while (!Globals.IsChainSynced)
                {
                    if (!syncWaitLogged && Globals.LastBlock.Height > 0)
                    {
                        LogUtility.Log($"VALIDATOR-STARTUP: Chain not synced yet. Height={Globals.LastBlock.Height}, Nodes={Globals.Nodes.Count}, ValidatorNodes={Globals.ValidatorNodes.Count}, BlockCasters={Globals.BlockCasters.Count}",
                            "ValidatorService.StartupValidatorProcess");
                        syncWaitLogged = true;
                    }
                    await Task.Delay(1000);
                }
                LogUtility.Log($"VALIDATOR-STARTUP: Chain synced at height {Globals.LastBlock.Height}. Starting validator services...", "ValidatorService.StartupValidatorProcess");
                
                // Scan recent blocks first to rebuild accurate validator state from consensus
                // Block-scan-based validator registry replaces startup DB scan
                // VBTCValidatorRegistry.GetActiveValidators() will scan blocks on-demand

                // Clean stale validator TXs from mempool before sending new ones
                // This prevents nonce conflicts and duplicate TXs after restart
                CleanStaleValidatorTxsFromMempool();

                _ = StartCasterAPIServer();
                _ = StartValidatorServer();
                Globals.IsFrostValidator = true; // Enable FROST server for validator nodes
                _ = FrostServer.Start();

                if (!_processExitCasterDepartureRegistered)
                {
                    _processExitCasterDepartureRegistered = true;
                    AppDomain.CurrentDomain.ProcessExit += (_, _) => AnnounceDepartureOnExitAsync().GetAwaiter().GetResult();
                }

                // Give servers a moment to bind their ports before checking reachability
                await Task.Delay(5000);

                Globals.LastBlockProducedTick = Environment.TickCount64;

                // Run port reachability check now that servers are listening
                ValidatorPortCheckService.RunValidatorPortCheck();

                _ = StartupValidators();
                _ = Task.Run(BlockHeightCheckLoop);
                _ = VBTCValidatorHeartbeatService.VBTCValidatorHeartbeatLoop();  // Start vBTC V2 validator heartbeat loop
                _ = Bitcoin.Services.VBTCCancellationVoteService.VoteLoop();     // Vote on withdrawal cancellations (escrow refunds)

                // Send vBTC V2 registration TX in the background after everything is loaded
                _ = SendVBTCV2RegistrationTx();
            }
        }

        private static int _departureAnnounced;
        /// <summary>Test seam: what tells the peers.</summary>
        internal static Func<Task> BroadcastDeparture = CasterDiscoveryService.BroadcastDeparture;

        /// <summary>This process ends without a notice: its peers keep the seat for its next start.</summary>
        internal static void KeepSeatOnExit() => Interlocked.Exchange(ref _departureAnnounced, 1);

        /// <summary>
        /// A caster that ends tells its peers, once: as an exit begins, while the stores its key is read from are open
        /// (NodeShutdown), or as the process ends for a reason that did not go through one.
        /// </summary>
        internal static async Task AnnounceDepartureOnExitAsync()
        {
            if (!_processExitCasterDepartureRegistered || !Globals.IsBlockCaster)
                return;
            // Bootstrap seeds never auto-depart: a process exit is not a resignation.
            // A coordinated seed shutdown must leave the persisted committee intact so
            // the next restart resumes under the existing record — only an explicit
            // /depart removes a seed from the committee.
            if (Globals.IsLocalBootstrapCaster)
                return;
            // /maintenance: a planned restart keeps the seat (peers hold it for 10 minutes).
            if (CasterSeatService.MaintenanceAnnounced)
                return;
            if (Interlocked.Exchange(ref _departureAnnounced, 1) != 0)
                return;
            try { await BroadcastDeparture(); }
            catch { /* best-effort */ }
        }

        internal static bool IsValidating(string address) => AccountData.GetSingleAccount(address)?.IsValidating == true;

        private static bool ExitWaits(string address) =>
            TransactionData.GetPool()?.FindOne(x => x.FromAddress == address && x.TransactionType == TransactionType.VBTC_V2_VALIDATOR_EXIT) != null;

        /// <summary>The operator starts validating: this node announces the validator again, at once, or after the exit it sent before, while that one still waits to be mined.</summary>
        internal static void ValidatingAgain() => (Globals.ValidatorExitSent, Globals.ValidatorStartedAfterExit) = (ExitWaits(Globals.ValidatorAddress), true);

        /// <summary>
        /// Whether this node does not announce its validator because it sent its exit. For good, until validating is started
        /// again; then only while that exit still waits to be mined: an announcement beside it takes its nonce, and the
        /// heartbeat loop announces the validator once it is out of the way.
        /// </summary>
        internal static bool KeepsQuietAfterExit()
        {
            if (!Globals.ValidatorExitSent) return false;
            if (!Globals.ValidatorStartedAfterExit || ExitWaits(Globals.ValidatorAddress)) return true;
            Globals.ValidatorExitSent = false;
            return false;
        }

        /// <summary>
        /// Removes stale validator lifecycle TXs from the mempool on startup.
        /// When a validator restarts, old heartbeat/register TXs may still be in the mempool.
        /// These can conflict with new TXs (same nonce) and cause block validation failures (-13 rollback).
        /// </summary>
        private static void CleanStaleValidatorTxsFromMempool()
        {
            try
            {
                var mempool = TransactionData.GetPool();
                if (mempool == null || mempool.Count() == 0) return;

                // An exit waiting from before the restart is kept, not cleaned: the operator asked for it. Sending it switched
                // validating off, so a node that starts with it on was started again since: it is quiet only while the exit waits
                // (KeepsQuietAfterExit). Off, with the address from config.txt say, it is quiet for good. An exit sent in this
                // run, before the chain was synced, is not touched.
                if (!Globals.ValidatorExitSent && ExitWaits(Globals.ValidatorAddress))
                    (Globals.ValidatorExitSent, Globals.ValidatorStartedAfterExit) = (true, IsValidating(Globals.ValidatorAddress));
                var staleTxTypes = new[]
                {
                    TransactionType.VBTC_V2_VALIDATOR_REGISTER,
                    TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT,
                };

                var staleTxs = mempool.FindAll()
                    .Where(x => x.FromAddress == Globals.ValidatorAddress && staleTxTypes.Contains(x.TransactionType))
                    .ToList();

                if (staleTxs.Any())
                {
                    foreach (var tx in staleTxs)
                    {
                        mempool.DeleteManySafe(x => x.Hash == tx.Hash);
                        LogUtility.Log($"Cleaned stale validator TX from mempool: {tx.Hash} (Type: {tx.TransactionType}, Nonce: {tx.Nonce})",
                            "ValidatorService.CleanStaleValidatorTxsFromMempool()");
                    }
                    LogUtility.Log($"Cleaned {staleTxs.Count} stale validator TX(s) from mempool on startup",
                        "ValidatorService.CleanStaleValidatorTxsFromMempool()");
                }
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Error cleaning stale validator TXs from mempool: {ex}",
                    "ValidatorService.CleanStaleValidatorTxsFromMempool()");
            }
        }

        private static async Task SendVBTCV2RegistrationTx()
        {
            try
            {
                // Its exit waits, or it was sent and nobody started validating again: a registration or heartbeat mined after it
                // would undo it and resume the bond.
                if (KeepsQuietAfterExit())
                {
                    LogUtility.Log("vBTC V2 registration not sent: this validator's exit was sent.", "ValidatorService.SendVBTCV2RegistrationTx()");
                    return;
                }

                // A validator whose FROST library has not passed its check neither registers nor reactivates: peers would
                // pick it for ceremonies it cannot take part in (FrostLibraryGate). This runs once at startup, so it waits
                // for the check, which runs alongside.
                await Bitcoin.FROST.FrostLibraryGate.WaitForCheckAsync(TimeSpan.FromMinutes(2));
                if (!Bitcoin.FROST.FrostLibraryGate.Ready)
                {
                    LogUtility.Log($"Cannot send vBTC V2 registration - {Bitcoin.FROST.FrostLibraryGate.Unavailable}.", "ValidatorService.SendVBTCV2RegistrationTx()");
                    return;
                }

                // Wait for ports to be verified open before sending any registration/heartbeat TXs
                var portWaitAttempts = 0;
                while (!Globals.PortsOpened && portWaitAttempts < 30)
                {
                    portWaitAttempts++;
                    await Task.Delay(5000);
                }
                if (!Globals.PortsOpened)
                {
                    LogUtility.Log("Cannot send vBTC V2 registration - ports not verified open. Validator may have been stopped.",
                        "ValidatorService.SendVBTCV2RegistrationTx()");
                    return;
                }

                var existingValidator = Bitcoin.Services.VBTCValidatorRegistry.GetValidator(Globals.ValidatorAddress);
                if (existingValidator != null)
                {
                    // Wait briefly for IP to be discovered before making decisions
                    var quickIpWait = 0;
                    while (string.IsNullOrEmpty(P2PClient.ValidatorReportedIP()) && quickIpWait < 6)
                    {
                        quickIpWait++;
                        await Task.Delay(5000);
                    }

                    var currentIp = P2PClient.ValidatorReportedIP();

                    if (existingValidator.IsActive)
                    {
                        // Check if IP address has changed since last registration
                        if (!string.IsNullOrEmpty(currentIp) && currentIp != existingValidator.IPAddress)
                        {
                            LogUtility.Log($"Validator {Globals.ValidatorAddress} IP changed from {existingValidator.IPAddress} to {currentIp}. Sending heartbeat TX with updated IP...",
                                "ValidatorService.SendVBTCV2RegistrationTx()");
                            await SendVBTCV2ReactivationTx(existingValidator);
                            return;
                        }

                        // ALWAYS send a heartbeat TX on startup to ensure network convergence.
                        // The local DB may show IsActive=true but other nodes may have marked us inactive.
                        // On-chain heartbeat is the only way to guarantee all nodes agree.
                        LogUtility.Log($"Validator {Globals.ValidatorAddress} appears active locally. Sending startup heartbeat TX to ensure network-wide convergence...",
                            "ValidatorService.SendVBTCV2RegistrationTx()");
                        await SendVBTCV2ReactivationTx(existingValidator);
                        return;
                    }
                    else
                    {
                        // Validator was marked inactive (e.g., went offline for extended period).
                        // Send a VBTC_V2_VALIDATOR_HEARTBEAT TX to reactivate on the network.
                        LogUtility.Log($"Validator {Globals.ValidatorAddress} found in vBTC V2 database but is INACTIVE. Sending reactivation TX...",
                            "ValidatorService.SendVBTCV2RegistrationTx()");
                        await SendVBTCV2ReactivationTx(existingValidator);
                        return;
                    }
                }

                LogUtility.Log($"Validator {Globals.ValidatorAddress} not found in vBTC V2 database. Waiting for readiness before sending registration...",
                    "ValidatorService.SendVBTCV2RegistrationTx()");

                var validator = AccountData.GetSingleAccount(Globals.ValidatorAddress);
                if (validator == null) return;

                var sTreiAcct = StateData.GetSpecificAccountStateTrei(validator.Address);
                if (sTreiAcct == null) return;

                // Wait for IP to be discovered (up to 90 seconds)
                var ipWaitAttempts = 0;
                while (string.IsNullOrEmpty(P2PClient.ValidatorReportedIP()) && ipWaitAttempts < 18)
                {
                    ipWaitAttempts++;
                    LogUtility.Log($"Waiting for IP discovery before vBTC V2 registration (attempt {ipWaitAttempts}/18)...",
                        "ValidatorService.SendVBTCV2RegistrationTx()");
                    await Task.Delay(5000);
                }

                // Wait for validator peer connections (up to 5 minutes)
                var peerWaitAttempts = 0;
                while (peerWaitAttempts < 60)
                {
                    var peerCount = Globals.Nodes.Values.Where(x => x.IsValidator).Count();
                    if (peerCount == 0) peerCount = Globals.ValidatorNodes.Count;
                    if (peerCount > 0) break;
                    peerWaitAttempts++;
                    LogUtility.Log($"Waiting for validator peer connections before vBTC V2 registration (attempt {peerWaitAttempts}/60)...",
                        "ValidatorService.SendVBTCV2RegistrationTx()");
                    await Task.Delay(5000);
                }

                // Wait for 10 new blocks to pass
                var registrationBlockTarget = Globals.LastBlock.Height + 10;
                LogUtility.Log($"Waiting for 10 blocks before vBTC V2 registration (target height: {registrationBlockTarget})...",
                    "ValidatorService.SendVBTCV2RegistrationTx()");
                while (Globals.LastBlock.Height < registrationBlockTarget)
                {
                    await Task.Delay(5000);
                }

                var ipAddress = P2PClient.ValidatorReportedIP();
                if (string.IsNullOrEmpty(ipAddress))
                {
                    LogUtility.Log($"Cannot send vBTC V2 registration - IP address not reported yet",
                        "ValidatorService.SendVBTCV2RegistrationTx()");
                    return;
                }

                // Ensure Base address is derived before building the TX payload
                Bitcoin.Services.ValidatorEthKeyService.EnsureBaseAddressInitialized();

                var signature = SignatureService.CreateSignature(validator.Address, AccountData.GetPrivateKey(validator), validator.PublicKey);

                // Create VBTC_V2_VALIDATOR_REGISTER transaction
                // Normalize Amount/Fee/ToAddress BEFORE Build() so the hash matches
                // what remote nodes compute after deserializing (prevents "hash not equal" errors)
                var registerTx = new Transaction
                {
                    Timestamp = TimeUtil.GetTime(),
                    FromAddress = validator.Address,
                    ToAddress = validator.Address.ToAddressNormalize(),
                    Amount = 0M.ToNormalizeDecimal(),
                    Fee = 0M.ToNormalizeDecimal(),
                    Nonce = sTreiAcct.Nonce,
                    TransactionType = TransactionType.VBTC_V2_VALIDATOR_REGISTER,
                    Data = JsonConvert.SerializeObject(new
                    {
                        ValidatorAddress = validator.Address,
                        IPAddress = ipAddress,
                        FrostPublicKey = validator.PublicKey,
                        BaseAddress = Globals.ValidatorBaseAddress,
                        RegistrationBlockHeight = Globals.LastBlock.Height,
                        IsS3C = Globals.IsS3CValidator,   // S3C §3.3/§3.4 — present on every register
                        Operator = Bitcoin.Services.SecurityFigures.DeclaredOperator(),   // TM-V2: "" when none
                        Signature = signature
                    })
                };

                registerTx.Build();
                var privateKey = AccountData.GetPrivateKey(validator);
                var txHash = registerTx.Hash;
                var valTxSignature = SignatureService.CreateSignature(txHash, privateKey, validator.PublicKey);
                registerTx.Signature = valTxSignature;

                try
                {
                    var result = await TransactionValidatorService.VerifyTX(registerTx);

                    if (result.Item1 == true)
                    {
                        if (registerTx.TransactionRating == null)
                        {
                            var rating = await TransactionRatingService.GetTransactionRating(registerTx);
                            registerTx.TransactionRating = rating;
                        }

                        if (!await TransactionData.AddToPool(registerTx, oneWaitingPerSender: true))
                        {
                            LogUtility.Log($"vBTC V2 registration not put in this node's pool (another transaction of {validator.Address} may be waiting); the heartbeat loop announces the validator later.",
                                "ValidatorService.SendVBTCV2RegistrationTx()");
                            return;
                        }
                        await P2PClient.SendTXMempool(registerTx);

                        LogUtility.Log($"vBTC V2 validator registration transaction created and broadcast for {validator.Address}: {registerTx.Hash}",
                            "ValidatorService.SendVBTCV2RegistrationTx()");

                        // NOTE: Do NOT save the validator to the local vBTC V2 database here.
                        // The validator will be saved when the registration TX is included in a block
                        // and processed by BlockValidatorService. Saving prematurely would cause
                        // the anti-spam checks in ProcessTxPool() and VerifyTX() to reject our own
                        // TX (they check if the validator is already active in the local DB).
                    }
                    else
                    {
                        ErrorLogUtility.LogError($"Transaction was not verified. Reason: {result.Item2}", "ValidatorService.SendVBTCV2RegistrationTx()");
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine("Error: {0}", ex.ToString());
                }
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Error sending vBTC V2 validator registration: {ex}",
                    "ValidatorService.SendVBTCV2RegistrationTx()");
            }
        }

        /// <summary>
        /// Sends a VBTC_V2_VALIDATOR_HEARTBEAT transaction to reactivate a validator that was
        /// marked inactive or to broadcast an updated IP address after a restart.
        /// This avoids the cost of a full re-registration when the validator is already known on-chain.
        /// </summary>
        private static async Task SendVBTCV2ReactivationTx(Bitcoin.Models.VBTCValidator existingValidator)
        {
            try
            {
                // Nor while the FROST library has not passed its check: peers would pick this validator (FrostLibraryGate).
                if (!Bitcoin.FROST.FrostLibraryGate.Ready)
                {
                    LogUtility.Log($"Cannot send vBTC V2 reactivation - {Bitcoin.FROST.FrostLibraryGate.Unavailable}.", "ValidatorService.SendVBTCV2ReactivationTx()");
                    return;
                }

                // Don't send reactivation TX if ports aren't verified open
                if (!Globals.PortsOpened)
                {
                    LogUtility.Log("Cannot send vBTC V2 reactivation - ports not verified open.",
                        "ValidatorService.SendVBTCV2ReactivationTx()");
                    return;
                }

                var validator = AccountData.GetSingleAccount(Globals.ValidatorAddress);
                if (validator == null) return;

                var sTreiAcct = StateData.GetSpecificAccountStateTrei(validator.Address);
                if (sTreiAcct == null) return;

                // Wait for IP to be discovered (up to 90 seconds)
                var ipWaitAttempts = 0;
                while (string.IsNullOrEmpty(P2PClient.ValidatorReportedIP()) && ipWaitAttempts < 18)
                {
                    ipWaitAttempts++;
                    LogUtility.Log($"Waiting for IP discovery before vBTC V2 reactivation (attempt {ipWaitAttempts}/18)...",
                        "ValidatorService.SendVBTCV2ReactivationTx()");
                    await Task.Delay(5000);
                }

                // Wait for validator peer connections (up to 5 minutes)
                var peerWaitAttempts = 0;
                while (peerWaitAttempts < 60)
                {
                    var peerCount = Globals.Nodes.Values.Where(x => x.IsValidator).Count();
                    if (peerCount == 0) peerCount = Globals.ValidatorNodes.Count;
                    if (peerCount > 0) break;
                    peerWaitAttempts++;
                    LogUtility.Log($"Waiting for validator peer connections before vBTC V2 reactivation (attempt {peerWaitAttempts}/60)...",
                        "ValidatorService.SendVBTCV2ReactivationTx()");
                    await Task.Delay(5000);
                }

                // Wait for 2 new blocks — fast startup to let the network know we're back quickly
                var reactivationBlockTarget = Globals.LastBlock.Height + VBTCValidatorHeartbeatService.STARTUP_HEARTBEAT_BLOCK_WAIT;
                LogUtility.Log($"Waiting for {VBTCValidatorHeartbeatService.STARTUP_HEARTBEAT_BLOCK_WAIT} blocks before vBTC V2 reactivation (target height: {reactivationBlockTarget})...",
                    "ValidatorService.SendVBTCV2ReactivationTx()");
                while (Globals.LastBlock.Height < reactivationBlockTarget)
                {
                    await Task.Delay(5000);
                }

                var ipAddress = P2PClient.ValidatorReportedIP();
                if (string.IsNullOrEmpty(ipAddress))
                {
                    LogUtility.Log($"Cannot send vBTC V2 reactivation - IP address not reported yet",
                        "ValidatorService.SendVBTCV2ReactivationTx()");
                    return;
                }

                // Ensure Base address is derived before building the TX payload
                Bitcoin.Services.ValidatorEthKeyService.EnsureBaseAddressInitialized();

                var signature = SignatureService.CreateSignature(validator.Address, AccountData.GetPrivateKey(validator), validator.PublicKey);

                // Create VBTC_V2_VALIDATOR_HEARTBEAT transaction for reactivation / IP update
                // Normalize Amount/Fee/ToAddress BEFORE Build() so the hash matches
                // what remote nodes compute after deserializing (prevents "hash not equal" errors)
                var reactivationTx = new Transaction
                {
                    Timestamp = TimeUtil.GetTime(),
                    FromAddress = validator.Address,
                    ToAddress = validator.Address.ToAddressNormalize(),
                    Amount = 0M.ToNormalizeDecimal(),
                    Fee = 0M.ToNormalizeDecimal(),
                    Nonce = sTreiAcct.Nonce,
                    TransactionType = TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT,
                    // As every heartbeat: before a change point it repeats this validator's roll call, which one without it takes back.
                    Data = VBTCValidatorHeartbeatService.HeartbeatData(new
                    {
                        ValidatorAddress = validator.Address,
                        IPAddress = ipAddress,
                        FrostPublicKey = validator.PublicKey,
                        BaseAddress = Globals.ValidatorBaseAddress,
                        ReactivationBlockHeight = Globals.LastBlock.Height,
                        PreviousIPAddress = existingValidator.IPAddress,
                        IsS3C = Globals.IsS3CValidator,   // S3C §3.3/§3.4 — present on every heartbeat
                        Operator = Bitcoin.Services.SecurityFigures.DeclaredOperator(),   // TM-V2: "" when none
                        Signature = signature
                    }, Globals.LastBlock.Height + 1)
                };

                reactivationTx.Build();
                var privateKey = AccountData.GetPrivateKey(validator);
                var txHash = reactivationTx.Hash;
                var valTxSignature = SignatureService.CreateSignature(txHash, privateKey, validator.PublicKey);
                reactivationTx.Signature = valTxSignature;

                try
                {
                    var result = await TransactionValidatorService.VerifyTX(reactivationTx);

                    if (result.Item1 == true)
                    {
                        if (reactivationTx.TransactionRating == null)
                        {
                            var rating = await TransactionRatingService.GetTransactionRating(reactivationTx);
                            reactivationTx.TransactionRating = rating;
                        }

                        if (!await TransactionData.AddToPool(reactivationTx, oneWaitingPerSender: true))
                        {
                            LogUtility.Log($"vBTC V2 reactivation not put in this node's pool (another transaction of {validator.Address} may be waiting); the heartbeat loop announces the validator later.",
                                "ValidatorService.SendVBTCV2ReactivationTx()");
                            return;
                        }
                        await P2PClient.SendTXMempool(reactivationTx);

                        LogUtility.Log($"vBTC V2 validator reactivation TX sent for {validator.Address}: {reactivationTx.Hash}",
                            "ValidatorService.SendVBTCV2ReactivationTx()");

                        // NOTE: Do NOT update the local DB here. The validator record will be
                        // updated when the heartbeat TX is included in a block and processed
                        // by BlockValidatorService. Updating prematurely could cause state
                        // inconsistency if the TX never makes it into a block.
                    }
                    else
                    {
                        ErrorLogUtility.LogError($"Reactivation transaction was not verified. Reason: {result.Item2}",
                            "ValidatorService.SendVBTCV2ReactivationTx()");
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine("Error: {0}", ex.ToString());
                }
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Error sending vBTC V2 validator reactivation: {ex}",
                    "ValidatorService.SendVBTCV2ReactivationTx()");
            }
        }

        private const int MAX_PORT_CHECK_RETRIES = 3;

        /// <summary>How the validator loop checks one of its own ports, and how long it waits: at its start, after a failed check, and between passes.</summary>
        internal static Func<string, int, bool> SelfPortCheck = PortUtility.IsPortOpen;
        internal static (TimeSpan Start, TimeSpan AfterFailedCheck, TimeSpan BetweenPasses) StartupWaits =
            (TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(15));

        /// <summary>
        /// Target number of validator SignalR connections to maintain.
        /// The loop will keep trying to connect until this many active connections exist.
        /// </summary>
        private const int TARGET_VAL_CONNECTIONS = 8;

        /// <summary>
        /// Populates the peer database with active validators discovered from committed blocks.
        /// Uses VBTCValidatorRegistry which scans the last 1000 blocks for REGISTER/HEARTBEAT TXs.
        /// 
        /// This is the primary validator discovery mechanism — blocks are the trust anchor.
        /// No gossip trust gates, rate limits, or cross-validation needed since the data
        /// comes from committed, validated blocks.
        /// </summary>
        /// <returns>True when at least one previously-unknown validator peer was inserted (or a demoted
        /// one was re-enabled), so the caller can dial immediately instead of waiting out its backoff.</returns>
        private static bool PopulateValidatorPeersFromBlocks()
        {
            bool newPeerAvailable = false;
            try
            {
                if (!Globals.IsChainSynced)
                    return false;

                var activeValidators = VBTCValidatorRegistry.GetActiveValidators();
                if (activeValidators == null || !activeValidators.Any())
                    return false;

                var myIP = Globals.ReportedIP?.Replace("::ffff:", "") ?? "";
                var peerDB = Peers.GetAll();
                if (peerDB == null)
                    return false;

                int upsertedCount = 0;

                foreach (var val in activeValidators)
                {
                    // Skip validators with no IP address
                    if (string.IsNullOrEmpty(val.IPAddress))
                        continue;

                    var cleanIP = val.IPAddress.Replace("::ffff:", "");

                    // Skip self
                    if (!string.IsNullOrEmpty(myIP) && cleanIP == myIP)
                        continue;

                    // Skip our own validator address
                    if (val.ValidatorAddress == Globals.ValidatorAddress)
                        continue;

                    // Skip banned IPs
                    if (Globals.BannedIPs.ContainsKey(cleanIP))
                        continue;

                    // Upsert into peer DB as a validator
                    var existingPeer = peerDB.FindOne(x => x.PeerIP == cleanIP);
                    if (existingPeer != null)
                    {
                        bool needsUpdate = false;

                        // Re-enable validator status if it was demoted due to failures
                        if (!existingPeer.IsValidator || existingPeer.ValidatorAddress != val.ValidatorAddress)
                        {
                            existingPeer.IsValidator = true;
                            existingPeer.ValidatorAddress = val.ValidatorAddress;
                            if (!string.IsNullOrEmpty(val.FrostPublicKey))
                                existingPeer.ValidatorPublicKey = val.FrostPublicKey;
                            needsUpdate = true;
                            newPeerAvailable = true;
                        }

                        if (!existingPeer.IsOutgoing)
                        {
                            existingPeer.IsOutgoing = true;
                            needsUpdate = true;
                        }

                        // CHURN-FIX: this used to zero FailCount on every 15s pass, which meant an
                        // unreachable validator was re-dialed every 30s forever with FailCount stuck at 1
                        // and the MAX_FAIL_COUNT_FOR_CONNECT gate could never engage. FailCount is now
                        // only reset by a successful connection (P2PValidatorClient.Connect). A peer that
                        // has hit the ceiling but is still heartbeating on-chain is clamped just below it,
                        // so it stays eligible at the maximum backoff instead of being retried instantly.
                        if (existingPeer.FailCount >= P2PValidatorClient.MaxFailCountForConnect)
                        {
                            var previousFailCount = existingPeer.FailCount;
                            existingPeer.FailCount = P2PValidatorClient.MaxFailCountForConnect - 1;
                            needsUpdate = true;

                            LogUtility.Log(
                                $"PEER-REHABILITATED: FailCount for {cleanIP} clamped to {existingPeer.FailCount} (was {previousFailCount}) — " +
                                $"validator {val.ValidatorAddress} found active on-chain; will retry at max backoff.",
                                "ValidatorService.PopulateValidatorPeersFromBlocks");
                        }

                        if (needsUpdate)
                        {
                            peerDB.UpdateSafe(existingPeer);
                            upsertedCount++;
                        }
                    }
                    else
                    {
                        var newPeer = new Peers
                        {
                            PeerIP = cleanIP,
                            IsIncoming = false,
                            IsOutgoing = true,
                            FailCount = 0,
                            IsValidator = true,
                            ValidatorAddress = val.ValidatorAddress,
                            ValidatorPublicKey = val.FrostPublicKey ?? "",
                            WalletVersion = Globals.CLIVersion
                        };
                        peerDB.InsertSafe(newPeer);
                        upsertedCount++;
                        newPeerAvailable = true;
                    }
                }

                if (upsertedCount > 0)
                {
                    LogUtility.Log(
                        $"BLOCK-DISCOVERY: Upserted {upsertedCount} validator peers from block scan. " +
                        $"Total active on-chain: {activeValidators.Count}, " +
                        $"ValidatorNodes connected: {Globals.ValidatorNodes.Values.Count(x => x.IsConnected)}",
                        "ValidatorService.PopulateValidatorPeersFromBlocks");
                }
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError(
                    $"Error populating validator peers from blocks: {ex.Message}",
                    "ValidatorService.PopulateValidatorPeersFromBlocks");
            }

            return newPeerAvailable;
        }

        // CHURN-FIX: throttle state for the validator connect routine. When the reachable validator
        // population is smaller than TARGET_VAL_CONNECTIONS the old loop re-ran ConnectToValidators
        // every 15s forever (thousands of log lines and failed dials per day per node). Now each pass
        // that makes no progress doubles the wait before the next attempt, capped at 5 minutes. A drop
        // in connected count or a newly discovered validator peer resets the wait to zero.
        private const int VAL_CONNECT_MAX_BACKOFF_MS = 5 * 60 * 1000;
        private static long _nextValConnectAttemptMs = 0;
        private static int _valConnectNoProgressStreak = 0;
        private static int _lastValConnectedCount = 0;

        /// <summary>Milliseconds to wait after a validator connect pass that made no progress.</summary>
        internal static long ValConnectBackoffMs(int noProgressStreak)
        {
            if (noProgressStreak <= 0)
                return 0;
            var exponent = Math.Clamp(noProgressStreak - 1, 0, 5); // 30s, 60s, 120s, 240s, 300s cap
            return Math.Min(30_000L << exponent, VAL_CONNECT_MAX_BACKOFF_MS);
        }

        internal static async Task StartupValidators()
        {
            //wait 5 seconds
            await Task.Delay(StartupWaits.Start);
            int portFailCount = 0;

            while (true)
            {
                if (string.IsNullOrEmpty(Globals.ValidatorAddress))
                    return;

                var myIP = Globals.ReportedIP;

                if(string.IsNullOrEmpty(myIP) || myIP == "")
                {
                    Console.WriteLine("Validator IP not yet reported. Retrying in 10 seconds...");
                    await Task.Delay(new TimeSpan(0, 0, 10));
                    continue;
                }

                Globals.IsValidatorPortOpen = SelfPortCheck(myIP, Globals.ValPort);
                Globals.IsValidatorAPIPortOpen = SelfPortCheck(myIP, Globals.ValAPIPort);
                Globals.IsFROSTAPIPortOpen = SelfPortCheck(myIP, Globals.FrostValidatorPort);

                if(!Globals.IsFROSTAPIPortOpen || !Globals.IsValidatorAPIPortOpen || !Globals.IsValidatorPortOpen)
                {
                    portFailCount++;
                    Globals.PortsOpened = false;

                    Console.WriteLine($"Validator Ports Not Open (attempt {portFailCount}/{MAX_PORT_CHECK_RETRIES}). Please open ports and try again.");
                    Console.WriteLine("Current Port Status");
                    AnsiConsole.WriteLine("Validator Port (" + Globals.ValPort + "): " + (Globals.IsValidatorPortOpen ? "[green]Open[/]" : "[red]Closed[/]"));
                    AnsiConsole.WriteLine("Validator API Port (" + Globals.ValAPIPort + "): " + (Globals.IsValidatorAPIPortOpen ? "[green]Open[/]" : "[red]Closed[/]"));
                    AnsiConsole.WriteLine("Frost API Port (" + Globals.FrostValidatorPort + "): " + (Globals.IsFROSTAPIPortOpen ? "[green]Open[/]" : "[red]Closed[/]"));

                    // The check is this node reaching its own address, which a slow or busy path fails for a while. The
                    // validator is not stopped for it: while the ports read closed it sends no heartbeat (PortsOpened) and
                    // opens no new validator connections, and it goes on from the next pass that finds them open.
                    if (portFailCount == MAX_PORT_CHECK_RETRIES)
                    {
                        Console.WriteLine("============================================================");
                        Console.WriteLine("VALIDATOR PORTS UNREACHABLE: Required ports are not reachable after " + MAX_PORT_CHECK_RETRIES + " attempts.");
                        Console.WriteLine("Please ensure your firewall/router has the following ports open:");
                        Console.WriteLine($"  Validator Port:     {Globals.ValPort}");
                        Console.WriteLine($"  Validator API Port: {Globals.ValAPIPort}");
                        Console.WriteLine($"  FROST API Port:     {Globals.FrostValidatorPort}");
                        Console.WriteLine("The ports are checked again every " + (int)StartupWaits.AfterFailedCheck.TotalSeconds + " seconds. No heartbeat is sent until they are reachable.");
                        Console.WriteLine("============================================================");
                        ErrorLogUtility.LogError($"Validator ports not reachable after {MAX_PORT_CHECK_RETRIES} attempts on IP {myIP}. ValPort={Globals.ValPort} open={Globals.IsValidatorPortOpen}, ValAPIPort={Globals.ValAPIPort} open={Globals.IsValidatorAPIPortOpen}, FrostPort={Globals.FrostValidatorPort} open={Globals.IsFROSTAPIPortOpen}. Checking again every {(int)StartupWaits.AfterFailedCheck.TotalSeconds} seconds.",
                            "ValidatorService.StartupValidators()");
                    }

                    await Task.Delay(StartupWaits.AfterFailedCheck);
                    continue;
                }

                // All ports verified open — update global flag and reset fail counter
                if (portFailCount >= MAX_PORT_CHECK_RETRIES)
                    LogUtility.Log("Validator ports are reachable again.", "ValidatorService.StartupValidators()");
                portFailCount = 0;
                Globals.PortsOpened = true;

                var delay = StartupWaits.BetweenPasses;

                try
                {
                    // Populate peer DB from on-chain validator registry (block-based discovery).
                    // This runs every loop iteration so new validators from new blocks get picked up.
                    var newPeerDiscovered = PopulateValidatorPeersFromBlocks();

                    var ConnectedCount = Globals.ValidatorNodes.Values.Where(x => x.IsConnected).Count();
                    if (ConnectedCount < TARGET_VAL_CONNECTIONS)
                    {
                        var nowMs = Environment.TickCount64;
                        var lostConnections = ConnectedCount < _lastValConnectedCount;
                        var attemptDue = nowMs >= _nextValConnectAttemptMs || lostConnections || newPeerDiscovered;

                        if (attemptDue)
                        {
                            await P2PValidatorClient.ConnectToValidators();

                            var newCount = Globals.ValidatorNodes.Values.Where(x => x.IsConnected).Count();
                            if (newCount < TARGET_VAL_CONNECTIONS)
                            {
                                if (newCount > ConnectedCount)
                                    _valConnectNoProgressStreak = 0;
                                else
                                    _valConnectNoProgressStreak++;

                                var backoffMs = ValConnectBackoffMs(_valConnectNoProgressStreak);
                                _nextValConnectAttemptMs = Environment.TickCount64 + backoffMs;

                                LogUtility.Log(
                                    $"VAL-CONNECT: {newCount}/{TARGET_VAL_CONNECTIONS} validator connections " +
                                    $"(target not yet met, next attempt in {backoffMs / 1000}s)",
                                    "ValidatorService.StartupValidators()");
                            }
                            else
                            {
                                _valConnectNoProgressStreak = 0;
                                _nextValConnectAttemptMs = 0;
                            }

                            ConnectedCount = newCount;
                        }
                    }
                    else
                    {
                        _valConnectNoProgressStreak = 0;
                        _nextValConnectAttemptMs = 0;
                    }

                    _lastValConnectedCount = ConnectedCount;

                    if(Globals.BlockCasters.Any())
                    {
                        var CasterConnectCount = Globals.BlockCasterNodes.Values.Where(x => x.IsConnected).Count();
                        if (CasterConnectCount < Globals.MaxBlockCasters)
                            await P2PValidatorClient.ConnectToBlockcaster();
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine(ex.ToString());
                }

                await Task.Delay(delay);
            }
        }
        public static void DoValidate() => VerifiedXCore.Utilities.SafeTask.Forget(DoValidateAsync(), "ValidatorService.DoValidate");

        private static async Task DoValidateAsync()
        {
            try
            {
                Console.Clear();
                var accountList = AccountData.GetPossibleValidatorAccounts();
                var accountNumberList = new Dictionary<string, Account>();

                if (accountList.Count() > 0)
                {
                    int count = 1;
                    accountList.ToList().ForEach(x => {
                        accountNumberList.Add(count.ToString(), x);
                        Console.WriteLine("********************************************************************");
                        Console.WriteLine("Please choose an address below to be a validator by typing its # and pressing enter.");

                        Console.WriteLine("\n #" + count.ToString());
                        Console.WriteLine("\nAddress :\n{0}", x.Address);
                        Console.WriteLine("\nAccount Balance:\n{0}", x.Balance);
                        count++;
                    });

                    var walletChoice = await ReadLineUtility.ReadLine();
                    while (walletChoice == "")
                    {
                        Console.WriteLine("You must choose a wallet please. Type a number from above and press enter please.");
                        walletChoice = await ReadLineUtility.ReadLine();
                    }
                    var account = accountNumberList[walletChoice];
                    Console.WriteLine("********************************************************************");
                    Console.WriteLine("The chosen validator address is:");
                    string validatorAddress = account.Address;
                    Console.WriteLine(validatorAddress);
                    Console.WriteLine("Are you sure you want to activate this address as a validator? (Type 'y' for yes and 'n' for no.)");
                    var confirmChoice = await ReadLineUtility.ReadLine();

                    if (confirmChoice == null)
                    {
                        Console.WriteLine("You must only type 'y' or 'n'. Please choose the correct option. (Type 'y' for yes and 'n' for no.)");
                        Console.WriteLine("Returning you to main menu...");
                        await Task.Delay(5000);
                        StartupService.MainMenu();
                    }
                    else if (confirmChoice.ToLower() == "n")
                    {
                        Console.WriteLine("Returning you to main menu in 3 seconds...");
                        await Task.Delay(3000);
                        StartupService.MainMenu();
                    }
                    else if (confirmChoice.ToLower() == "y")
                    {
                        Console.Clear();
                        Console.WriteLine("Please type a unique name for your node to be known by. If you do not want a name leave this blank and one will be assigned. (Ex. NodeSwarm_1, TexasNodes, Node1337, AaronsNode, etc.)");
                        var nodeName = await ReadLineUtility.ReadLine();

                        if (!string.IsNullOrWhiteSpace(nodeName))
                        {
                            var nodeNameCheck = UniqueNameCheck(nodeName);

                            while (nodeNameCheck == false)
                            {
                                Console.WriteLine("Please choose another name as we show that as taken. (Ex. NodeSwarm_1, TexasNodes, Node1337, AaronsNode, etc.)");
                                nodeName = await ReadLineUtility.ReadLine();
                                nodeNameCheck = UniqueNameCheck(nodeName);
                            }

                            var result = await StartValidating(account, nodeName);
                            StartupService.MainMenu();
                            Console.WriteLine(result);
                            Console.WriteLine("Returned to main menu.");
                        }
                    }
                    else
                    {
                        StartupService.MainMenu();
                        Console.WriteLine("Unexpected input detected.");
                        Console.WriteLine("Returned to main menu.");
                    }

                }
                else
                {
                    StartupService.MainMenu();
                    Console.WriteLine("********************************************************************");
                    Console.WriteLine("Insufficient balance to validate.");
                    Console.WriteLine("Returned to main menu.");
                }
            }
            catch (Exception ex) { }
        }
        public static async Task<string> StartValidating(Account account, string uName = "", bool argsPassed = false)
        {
            string output = "";
            Validators validator = new Validators();

            if(Globals.V4Height == Globals.LastBlock.Height + 1)
            {
                await GenesisValidatorStart(account, uName);
                return "Account found and activated as a validator! Thank you for service to the network!";
            }

            var valCount = Globals.Nodes.Values.Where(x => x.IsValidator).Count();
            valCount = valCount == 0 ? Globals.ValidatorNodes.Count : valCount;
            if(valCount == 0)
            {
                return "Validator connection count is currently zero. Please stop and restart wallet to attempt to reconnect to validators."; 
            }    

            if (account == null) 
            {
                return "Account not found locally. Please ensure the account specified is stored locally.";
            }
            else
            {
                var sTreiAcct = StateData.GetSpecificAccountStateTrei(account.Address);

                if (sTreiAcct == null)
                {
                    return "Account not found in the State Trei. Please send funds to desired account and wait for at least 1 confirm.";
                }
                if (sTreiAcct != null && sTreiAcct.Balance < ValidatorRequiredAmount())
                {
                    return $"Account Found, but does not meet the minimum of {ValidatorRequiredAmount()} VFX. Please send funds to get account balance to {Globals.ValidatorRequiredRBX} RBX.";
                }
                if (!string.IsNullOrWhiteSpace(uName) && UniqueNameCheck(uName) == false)
                {
                    return "Unique name has already been taken. Please choose another.";
                }
                if (sTreiAcct != null && sTreiAcct.Balance >= ValidatorRequiredAmount())
                {
                    //validate account with signature check
                    var signature = SignatureService.CreateSignature(account.Address, AccountData.GetPrivateKey(account), account.PublicKey);

                    var verifySig = SignatureService.VerifySignature(account.Address, account.Address, signature);

                    if (verifySig == false)
                    {
                        return "Signature check has failed. Please provide correct private key for public address: " + account.Address;
                    }

                    //need to request validator list from someone. 

                    var accounts = AccountData.GetAccounts();
                    var IsThereValidator = accounts.FindOne(x => x.IsValidating == true);
                    if (IsThereValidator != null)
                    {
                        return "This wallet already has a validator active on it. You can only have 1 validator active per wallet: " + IsThereValidator.Address;
                    }

                    var validatorTable = Validators.Validator.GetAll();

                    var validatorCount = validatorTable.Query().Where(x => x.NodeIP != "SELF").Count();
                    if (validatorCount > 0)
                    {
                        return "Account is already a validator";
                    }
                    else
                    {

                        var myIP = Globals.ReportedIP;

                        if (string.IsNullOrEmpty(myIP) || myIP == "")
                        {
                            return "Validator IP not yet reported. Please try again in 10 seconds.";
                        }

                        Globals.IsValidatorPortOpen = PortUtility.IsPortOpen(myIP, Globals.ValPort);
                        Globals.IsValidatorAPIPortOpen = PortUtility.IsPortOpen(myIP, Globals.ValAPIPort);
                        Globals.IsFROSTAPIPortOpen = PortUtility.IsPortOpen(myIP, Globals.FrostValidatorPort);

                        //if (!Globals.IsFROSTAPIPortOpen || !Globals.IsValidatorAPIPortOpen || !Globals.IsValidatorPortOpen)
                        //{
                        //    return $"Port Status: Main Port Open: {Globals.IsValidatorPortOpen} | Validator API Port Open: {Globals.IsValidatorAPIPortOpen} | FROST Port Open: {Globals.IsFROSTAPIPortOpen}";
                        //}

                        //add total num of validators to block
                        validator.NodeIP = "SELF"; //this is as new as other users will fill this in once connected
                        validator.Amount = account.Balance;
                        validator.Address = account.Address;
                        validator.EligibleBlockStart = -1;
                        validator.UniqueName = uName == "" ? Guid.NewGuid().ToString() : uName;
                        validator.IsActive = true;
                        validator.Signature = signature;
                        validator.FailCount = 0;
                        validator.Position = validatorTable.FindAll().Count() + 1;
                        validator.NodeReferenceId = BlockchainData.ChainRef;
                        validator.WalletVersion = Globals.CLIVersion;
                        validator.LastChecked = DateTime.UtcNow;

                        validatorTable.InsertSafe(validator);

                        account.IsValidating = true;
                        var accountTable = AccountData.GetAccounts();
                        var saveResult = accountTable.UpdateSafe(account);

                        Globals.ValidatorAddress = validator.Address;
                        Globals.ValidatorPublicKey = account.PublicKey;
                        ValidatingAgain(); // announce as usual

                        output = "Account found and activated as a validator! Thank you for service to the network!";

                        if (!argsPassed)
                        {
                            _ = StartupValidatorProcess();
                        }
                    }
                }
                else
                {
                    return "Insufficient balance to validate.";
                }
            }

            return output;
        }

        /// <summary>
        /// Sends the validator exit transaction for an address this wallet holds: the graceful way out. On chain the
        /// validator stops counting at once; its bonded stake unlocks ValidatorBond.WaitAfter its height after the
        /// exit is mined. Works whether or not this node is validating right now (a validator that has gone quiet is
        /// still bonded and exits the same way). Returns the transaction hash, or why it was not sent.
        /// </summary>
        public static async Task<(bool Ok, string Message)> SendValidatorExit(string address)
        {
            try
            {
                // Before the bonds start an exit frees nothing, and an exit mined then is judged by rules that read each
                // node's own view of who is a validator (a node still syncing has none and refused the block). None is sent.
                var next = (Globals.LastBlock?.Height ?? 0) + 1;
                if (!ValidatorBond.Active(next))
                    return (false, $"The validator bond starts at block {Globals.ValidatorBondHeight}. Before it no stake is locked and no exit transaction is needed; none was sent.");
                var account = AccountData.GetSingleAccount(address);
                if (account == null) return (false, $"This wallet does not hold the key for {address}.");
                // A registration or heartbeat of this validator still waiting to be mined would, mined after the exit,
                // put the validator back in and resume the bond.
                if (TransactionData.GetPool().Find(x => x.FromAddress == address).Any(x =>
                        x.TransactionType == TransactionType.VBTC_V2_VALIDATOR_REGISTER || x.TransactionType == TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT))
                    return (false, $"A registration or heartbeat of {address} is still waiting to be mined; mined after the exit it would undo it. Send the exit once it is mined.");
                // Once nonces are enforced an address has one transaction waiting at a time: an exit built beside another
                // (a caster's bridge transaction, say) took its nonce, and block building kept only one of the two.
                if (AccountStateTrei.NonceForOwnTransaction(address).Waits != null)
                    return (false, $"Another transaction of {address} is still waiting to be mined; the exit takes the next nonce, so send it once that one is mined.");
                var from = StateData.GetSpecificAccountStateTrei(address);
                if (from == null) return (false, $"{address} has no account in chain state.");
                var privateKey = AccountData.GetPrivateKey(account);
                if (privateKey == null) return (false, "The wallet is locked: unlock it to sign the exit.");

                // Normalize Amount/Fee/ToAddress BEFORE Build() so the hash matches what remote nodes compute.
                var exitTx = new Transaction
                {
                    Timestamp = TimeUtil.GetTime(),
                    FromAddress = address,
                    ToAddress = address.ToAddressNormalize(),
                    Amount = 0M.ToNormalizeDecimal(),
                    Fee = 0M.ToNormalizeDecimal(),
                    Nonce = from.Nonce,
                    TransactionType = TransactionType.VBTC_V2_VALIDATOR_EXIT,
                    Data = JsonConvert.SerializeObject(new
                    {
                        ValidatorAddress = address,
                        ExitBlockHeight = Globals.LastBlock.Height,
                        Signature = SignatureService.CreateSignature(address, privateKey, account.PublicKey)
                    })
                };
                exitTx.Build();
                exitTx.Signature = SignatureService.CreateSignature(exitTx.Hash, privateKey, account.PublicKey);

                var verified = await TransactionValidatorService.VerifyTX(exitTx);
                if (!verified.Item1) return (false, verified.Item2);
                if (exitTx.TransactionRating == null)
                    exitTx.TransactionRating = await TransactionRatingService.GetTransactionRating(exitTx);

                // The mempool holds one exit per validator, and once nonces are enforced one transaction of an address at a
                // time: a second is not added, and is not sent to peers either.
                if (!await TransactionData.AddToPool(exitTx, oneWaitingPerSender: true))
                    return (false, $"The exit of {address} was not added to this node's mempool: an exit or another of its transactions is probably waiting to be mined; send it again once that one is mined.");
                // From here this node does not announce the validator again (see Globals.ValidatorExitSent). Set once
                // the exit is in the pool: set before, a failure there left the node silent and not exited.
                if (address == Globals.ValidatorAddress) (Globals.ValidatorExitSent, Globals.ValidatorStartedAfterExit) = (true, false);
                // Off from here, not only once the peers were waited for: a node that starts with validating on, beside an exit that
                // still waits, was then started again by its operator (CleanStaleValidatorTxsFromMempool).
                if (AccountData.GetSingleAccount(address) is { IsValidating: true } validating)
                {
                    validating.IsValidating = false;
                    AccountData.GetAccounts().UpdateSafe(validating);
                }
                // A pooled exit is answered as sent whatever the peers answer (TransactionData.RelayOwn): the node stops, as
                // it did before (ExitValidator); the API marks the answer when no peer took it yet.
                await TransactionData.RelayOwn(exitTx, pooled: true);
                LogUtility.Log($"Validator {address} exit transaction sent: {exitTx.Hash}", "ValidatorService.SendValidatorExit()");
                return (true, exitTx.Hash);
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Error sending the validator exit for {address}: {ex}", "ValidatorService.SendValidatorExit()");
                return (false, ex.Message);
            }
        }

        /// <summary>
        /// Stops validating on this node. <paramref name="sendExit"/>: also send the on-chain exit for the validating
        /// account first, which is what frees a bonded stake (after the wait). The operator's own stop does; a stop the
        /// node makes by itself (ports unreachable, a balance problem) does not, since an exit also ends the bond's age
        /// and should be the operator's decision. Returns what happened to the exit, or null when none was asked for.
        /// </summary>
        public static async Task<string?> DoMasterNodeStop(bool sendExit)
        {
            string? exitNote = null;
            var startedAgain = false;
            if (sendExit)
            {
                try
                {
                    var validating = AccountData.GetAccounts().FindAll().Where(x => x.IsValidating).Select(x => x.Address).ToList();
                    if (validating.Count == 0 && !string.IsNullOrEmpty(Globals.ValidatorAddress)) validating.Add(Globals.ValidatorAddress);
                    foreach (var address in validating)
                    {
                        var (ok, message) = await SendValidatorExit(address);
                        startedAgain = ok && IsValidating(address); // the exit switched it off: turned on while the peers were waited for
                        exitNote = ok
                            ? $"Exit transaction {(TransactionData.NotRelayedNoteFor(message) is { } waits ? $"accepted by this node for {address}: {message}; {NotRelayedAnswer.Warning(waits)}" : $"sent for {address}: {message}.")} Its {ValidatorRequiredAmount()} VFX stake unlocks {ValidatorBond.WaitForAnExitNowWords} after the exit is mined."
                            : !ValidatorBond.Active((Globals.LastBlock?.Height ?? 0) + 1) ? message
                            : $"The exit transaction for {address} was NOT sent: {message}. The stake stays bonded until an exit is mined (ExitValidator).";
                    }
                }
                catch (Exception ex)
                {
                    exitNote = $"The exit transaction was NOT sent: {ex.Message}";
                }
            }
            if (!startedAgain) await DoMasterNodeStop();
            return exitNote;
        }

        public static async Task DoMasterNodeStop()
        {
            try
            {
                Globals.ValidatorStartedAfterExit = false; // an exit that waits is the last word again (KeepsQuietAfterExit)
                var accounts = AccountData.GetAccounts();
                var myAccounts = accounts.FindAll().ToList();

                if (myAccounts.Count() > 0)
                {
                    myAccounts.ForEach(x => {
                        x.IsValidating = false;
                    });

                    accounts.UpdateSafe(myAccounts);
                }

                var validators = Validators.Validator.GetAll();
                validators.DeleteAllSafe();

                await P2PValidatorClient.DisconnectValidators();


                Console.WriteLine("Validator database records have been reset.");
            }
            catch (Exception ex)
            {                
                ErrorLogUtility.LogError($"Error Clearing Validator Info. Error message: {ex.ToString()}", "ValidatorService.DoMasterNodeStop()");
            }
        }

        public static async Task<string?> SuspendMasterNode()
        {
            try
            {
                var accounts = AccountData.GetAccounts();
                var valAccount = accounts.Query().Where(x => x.IsValidating == true).FirstOrDefault();

                if (valAccount != null)
                {
                    valAccount.IsValidating = false;
                    accounts.UpdateSafe(valAccount);
                    VerifiedXCore.Bitcoin.FROST.FrostHolderIdentity.RememberStopped(Globals.ValidatorAddress); // its shares stay filed under it
                    Globals.ValidatorAddress = "";
                    Globals.ValidatorPublicKey = "";
                    return valAccount.Address;
                }
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Error Clearing Validator Info. Error message: {ex.ToString()}", "ValidatorService.DoMasterNodeStop()");
            }

            return null;
        }

        public static async Task UpdateBlockMemory(long height)
        {
            try
            {
                Globals.BlockQueueBroadcasted.TryRemove(height, out _);
                Globals.NetworkBlockQueue.TryRemove(height, out _);
                Globals.BackupProofs.TryRemove(height, out _);
                Globals.WinningProofs.TryRemove(height, out _);
                Globals.FinalizedWinner.TryRemove(height, out _);
            }
            catch(Exception ex) { ErrorLogUtility.LogError($"Error: {ex}", "ValidatorService.UpdateBlockMemory()"); }
        }

        public static async Task UpdateProofBlockHashDictionary(long currentHeight, string hash)
        {
            if(currentHeight % 7 == 0)
            {
                Globals.ProofBlockHashDict.TryAdd(currentHeight + 7, hash);
                if (Globals.ProofBlockHashDict.Count() > 3)
                {
                    var oldestRecord = Globals.ProofBlockHashDict.OrderBy(kv => kv.Key).FirstOrDefault();
                    Globals.ProofBlockHashDict.TryRemove(oldestRecord.Key, out _);
                }
            }
        }

        public static async Task PerformErrorCountCheck()
        {
            if (Globals.AdjNodes.Values.Any(x => x.LastTaskErrorCount > 3))
            {
                var adjNodesWithErrors = Globals.AdjNodes.Values.Where(x => x.LastTaskErrorCount > 3).ToList();
                foreach (var adjNode in adjNodesWithErrors)
                {
                    var result = await ResetAdjConnection(adjNode);
                    if(!result)
                    {
                        ErrorLogUtility.LogError($"Failed to reset Adj connection to: {adjNode.Address} on IP: {adjNode.IpAddress}. See exception above.", "ValidatorService.PerformErrorCountCheck()");
                    }
                }
            }
        }

        public static async Task<bool> ValidatorErrorReset()
        {
            //Disconnect from adj
            try
            {
                //Do a block check to ensure all blocks are present.
                await BlockDownloadService.GetAllBlocks();
                await Task.Delay(500);
                //Reset validator variable.
                StartupService.SetValidator();

                return true;
            }
            catch(Exception ex)
            {
                ErrorLogUtility.LogError($"Error Running ValidatorErrorReset(). Error: {ex.ToString()}", "ValidatorService.ValidatorErrorReset()");
            }

            return false;
        }

        public static async Task<bool> ResetAdjConnection(AdjNodeInfo adjInfo)
        {
            //Disconnect from adj
            try
            {
                await adjInfo.Connection.DisposeAsync();
                Globals.AdjNodes[adjInfo.IpAddress].LastTaskErrorCount = 0;
                Globals.AdjNodes[adjInfo.IpAddress].LastTaskError = false;
                Globals.AdjNodes[adjInfo.IpAddress].LastWinningTaskError = false;
                //Do a block check to ensure all blocks are present.
                await BlockDownloadService.GetAllBlocks();
                await Task.Delay(500);

                return true;
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Error Running ResetAdjConnection(). Error: {ex.ToString()}", "ValidatorService.ResetAdjConnection()");
            }

            return false;
        }


        public static bool ValidateTheValidator(Validators validator)
        {
            bool result = false;
            var sTreiAcct = StateData.GetSpecificAccountStateTrei(validator.Address);

            if (sTreiAcct == null)
            {
                //output = "Account not found in the State Trei. Please send funds to desired account and wait for at least 1 confirm.";
                return result;
            }
            if (sTreiAcct != null && sTreiAcct.Balance < ValidatorService.ValidatorRequiredAmount())
            {
                return result;
            }
            if (!string.IsNullOrWhiteSpace(validator.UniqueName) && UniqueNameCheck(validator.UniqueName) == false)
            {
                //output = "Unique name has already been taken. Please choose another.";
                return result;
            }
            if (sTreiAcct != null && sTreiAcct.Balance >= ValidatorService.ValidatorRequiredAmount())
            {
                result = true; //success
            }

            return result;
        }

        public static void StopValidating(Validators validator) => VerifiedXCore.Utilities.SafeTask.Forget(StopValidatingAsync(validator), "ValidatorService.StopValidating");

        private static async Task StopValidatingAsync(Validators validator)
        {
            try
            {
                var accounts = AccountData.GetAccounts();
                var myAccount = accounts.FindOne(x => x.Address == validator.Address);

                if (myAccount == null)
                {
                    ErrorLogUtility.LogError($"Account not found for validator {validator.Address}",
                        "ValidatorService.StopValidating()");
                    return;
                }

                // Called by the wallet when a send would leave a validating account's local balance under the validator
                // amount. Under the bond such a send cannot take the stake (consensus refuses it) and the local balance
                // only looks short because of sends still pending: nothing is stopped, and no exit is sent from here (an
                // exit ends the bond's age and is the operator's decision: V1/TurnOffValidator, VBTC/ExitValidator).
                // An account that is not bonded stops validating locally, as before.
                var next = (Globals.LastBlock?.Height ?? 0) + 1;
                if (ValidatorBond.Active(next) && ValidatorBond.Holds(ValidatorBond.Row(validator.Address), next))
                    return;

                // Update local state
                myAccount.IsValidating = false;
                accounts.UpdateSafe(myAccount);

                var validators = Validators.Validator.GetAll();
                validators.Delete(validator.Id);

                await P2PValidatorClient.DisconnectValidators();

                ValidatorLogUtility.Log($"Validating has stopped.", "ValidatorService.StopValidating()");
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Error stopping validator: {ex}", "ValidatorService.StopValidating()");
            }
        }

        public static decimal ValidatorRequiredAmount()
        {
            return 5_000M;
        }

        public static void ClearOldValidator() => VerifiedXCore.Utilities.SafeTask.Forget(ClearOldValidatorAsync(), "ValidatorService.ClearOldValidator");

        private static async Task ClearOldValidatorAsync()
        {
            try
            {
                var validators = Validators.Validator.GetOldAll();
                var validatorList = validators.FindAll().ToList();

                if (validatorList.Count() > 0)
                {
                    var accounts = AccountData.GetAccounts();
                    var myAccounts = accounts.FindAll().ToList();

                    if (myAccounts.Count() > 0)
                    {
                        myAccounts.ForEach(x => {
                            x.IsValidating = false;
                        });

                        accounts.UpdateSafe(myAccounts);
                    }

                    validators.DeleteAllSafe();

                    Globals.ValidatorAddress = "";
                    Globals.ValidatorPublicKey = "";

                }

            }
            catch (Exception ex)
            {                
            }
        }

        public static void ClearDuplicates() => VerifiedXCore.Utilities.SafeTask.Forget(ClearDuplicatesAsync(), "ValidatorService.ClearDuplicates");

        private static async Task ClearDuplicatesAsync()
        {
            try
            {
                var validators = Validators.Validator.GetAll();
                var validatorList = validators.FindAll().ToList();

                if(validatorList.Count() > 0)
                {
                    List<Validators> dups = validatorList.GroupBy(x => new {
                        x.Address,
                        x.NodeIP
                    })
                    .Where(x => x.Count() > 1)
                    .Select(x => x.First())
                    .ToList();

                    if (dups.Count() > 0)
                    {
                        dups.ForEach(x =>
                        {
                            var dupList = validatorList.Where(y => y.Address == x.Address && y.NodeIP == x.NodeIP).ToList();
                            if (dupList.Exists(z => z.IsActive == true))
                            {
                                var dupsDel = dupList.Where(z => z.IsActive == false).ToList();
                                validators.DeleteManySafe(z => z.Address == x.Address && z.IsActive == false);
                            }
                            else
                            {
                                var countRem = dupList.Count() - 1;
                                var dupsDel = dupList.Take(countRem);
                                dupsDel.ToList().ForEach(d =>
                                {
                                    validators.DeleteManySafe(p => p.Id == d.Id);
                                });
                            }
                        });
                    }
                }
                
            }
            catch (Exception ex)
            {                
            }
        }

        public static bool UniqueNameCheck(string uName)
        {
            bool output = false;
            var validatorTable = Validators.Validator.GetAll();
            var uNameCount = validatorTable.FindAll().Where(x => x.UniqueName.ToLower() == uName.ToLower()).Count();

            if (uNameCount == 0)
                output = true;

            return output;

        }

        public static async Task ValidatingMonitorService()
        {
            if (Globals.AdjudicateAccount != null)
                return;

            while(true)
            {
                var delay = Task.Delay(120000);

                if (Globals.StopAllTimers && !Globals.IsChainSynced)
                {
                    await delay;
                    continue;
                }

                if(string.IsNullOrEmpty(Globals.ValidatorAddress))
                {
                    await delay;
                    continue;
                }

                if(Globals.AdjNodes.Count == 0)
                {
                    await delay;
                    continue;
                }

                await ValidatorMonitorServiceLock.WaitAsync();
                try
                {
                    if(Globals.ValidatorLastBlockHeight != 0)
                    {
                        if(Globals.LastBlock.Height - Globals.ValidatorLastBlockHeight <= 2)
                        {
                            //potentiall issue
                            Globals.ValidatorIssueCount += 1;
                            Globals.ValidatorErrorMessages.Add($"Time: {DateTime.Now} Block Heights are behind.");
                        }
                        else
                        {
                            Globals.ValidatorLastBlockHeight = Globals.LastBlock.Height;
                            Globals.ValidatorErrorMessages.RemoveAll(x => x.Contains("Block Heights are behind."));
                        }

                        var valAccount = AccountData.GetSingleAccount(Globals.ValidatorAddress);
                        if(valAccount != null)
                        {
                            if(valAccount.Balance < ValidatorService.ValidatorRequiredAmount())
                            {
                                Globals.ValidatorIssueCount += 1;
                                Globals.ValidatorErrorMessages.Add($"Time: {DateTime.Now} Balance Error. Please ensure you have proper amount.");
                                Globals.ValidatorBalanceGood = false;
                                await DoMasterNodeStop();
                            }
                            else
                            {
                                Globals.ValidatorBalanceGood = true;
                            }
                        }
                        else
                        {
                            Globals.ValidatorIssueCount += 1;
                            Globals.ValidatorErrorMessages.Add($"Time: {DateTime.Now} Validator Account Missing");
                        }

                        if(Globals.TimeSyncError)
                        {
                            Globals.ValidatorIssueCount += 1;
                            Globals.ValidatorErrorMessages.Add($"Time: {DateTime.Now} Node system time is out of sync. Please correct.");
                        }

                        var adjNodes = Globals.AdjNodes.Values.Where(x => x.IsConnected).ToList();
                        if(adjNodes.Count < 1)
                        {
                            Globals.ValidatorIssueCount += 1;
                            Globals.ValidatorErrorMessages.Add($"Time: {DateTime.Now} ADJ Connections are 1 or less.");
                        }
                        else
                        {
                            Globals.ValidatorErrorMessages.RemoveAll(x => x.Contains("ADJ Connections are 1 or less."));
                            var currentTime = DateTime.Now.AddMinutes(-2);

                            var lastSendTime = adjNodes.Max(x => x.LastTaskSentTime);
                            var lastReceiveTime = adjNodes.Max(x => x.LastTaskResultTime);

                            if(lastSendTime != null && lastReceiveTime != null)
                            {
                                if (lastSendTime < currentTime) 
                                { 
                                    Globals.ValidatorSending = false; 
                                    Globals.ValidatorIssueCount += 1; 
                                    Globals.ValidatorErrorMessages.Add($"Time: {DateTime.Now} Behind on sending Task to ADJs."); 
                                }
                                else 
                                { 
                                    Globals.ValidatorSending = true; 
                                    Globals.ValidatorErrorMessages.RemoveAll(x => x.Contains("Behind on sending Task to ADJs.")); 
                                }

                                if (lastReceiveTime < currentTime) 
                                { 
                                    Globals.ValidatorReceiving = false; 
                                    Globals.ValidatorIssueCount += 1;
                                    Globals.ValidatorErrorMessages.Add($"Time: {DateTime.Now} Behind on receiving Task Answers from ADJs.");
                                }
                                else 
                                { 
                                    Globals.ValidatorReceiving = true; 
                                    Globals.ValidatorErrorMessages.RemoveAll(x => x.Contains("Behind on receiving Task Answers from ADJs.")); 
                                }
                            }
                            else
                            {
                                if (lastSendTime == null)
                                    Globals.ValidatorSending = false;
                                if (lastReceiveTime == null)
                                    Globals.ValidatorReceiving = false;
                                //send variable to false that sending and receiving is not happening.
                                Globals.ValidatorIssueCount += 1;
                            }
                        }
                    }
                    else
                    {
                        Globals.ValidatorLastBlockHeight = Globals.LastBlock.Height;
                    }

                    if(Globals.ValidatorIssueCount >= 10)
                    {
                        ConsoleWriterService.OutputMarked("[red]Validator has had the following issues to report. Please ensure node is operating correctly[/]");
                        foreach (var issue in Globals.ValidatorErrorMessages)
                        {
                            ConsoleWriterService.OutputMarked($"[yellow]{issue}[/]");
                        }

                        Globals.ValidatorIssueCount = 0;
                    }
                }
                finally
                {
                    ValidatorMonitorServiceLock.Release();
                }

                await delay;
            }
        }

        public static async Task ValidatorCountRun()
        {
            while (true)
            {
                var delay = Task.Delay(new TimeSpan(0,10,0));
                if (Globals.StopAllTimers && !Globals.IsChainSynced)
                {
                    await delay;
                    continue;
                }
                await ValidatorCountServiceLock.WaitAsync();
                try
                {
                    var startDate = DateTimeOffset.UtcNow.AddDays(-30).ToUnixTimeSeconds();
                    var valsToRemove = Globals.ActiveValidatorDict.Where(x => x.Value < startDate).Select(x => x.Key).ToList();
                    if(valsToRemove.Any())
                    {
                        foreach (var val in valsToRemove)
                        {
                            Globals.ActiveValidatorDict.TryRemove(val, out _);
                        }
                    }
                }
                finally
                {
                    ValidatorCountServiceLock.Release();
                }

                await delay;
            }
        }

        public static async Task GetActiveValidators()
        {
            var startDate = DateTimeOffset.UtcNow.AddDays(-30).ToUnixTimeSeconds();
            var blockSub = 3456 * 30;
            var lastHeight = Globals.LastBlock.Height;
            var startHeight = lastHeight - blockSub;

            //temporarily removed due to memory constraints. 
            //var startBlock = BlockchainData.GetBlocks().Find(Query.All(Query.Descending)).Where(x => x.Timestamp <= startDate).FirstOrDefault();

            if(startHeight > 0)
            {
                var currentHeight = lastHeight;
                for (long i = startHeight; i < currentHeight; i++)
                {
                    var block = BlockchainData.GetBlocks().Query().Where(x => x.Height == i).FirstOrDefault();
                    if (block != null)
                    {
                        if (!Globals.ActiveValidatorDict.ContainsKey(block.Validator))
                            Globals.ActiveValidatorDict.TryAdd(block.Validator, block.Timestamp);
                        else
                            Globals.ActiveValidatorDict[block.Validator] = block.Timestamp;
                    }
                }
            }
        }

        public static async Task UpdateActiveValidators(Block? block)
        {
            try
            {
                if (block != null)
                {
                    if (!Globals.ActiveValidatorDict.ContainsKey(block.Validator))
                        Globals.ActiveValidatorDict.TryAdd(block.Validator, block.Timestamp);
                    else
                        Globals.ActiveValidatorDict[block.Validator] = block.Timestamp;
                }
            }
            catch(Exception ex) { ErrorLogUtility.LogError($"Error: {ex}", "ValidatorService.UpdateActiveValidators()"); }
            
        }

        private static async Task<string> GenesisValidatorStart(Account account, string uName = "")
        {
            string output = "";
            Validators validator = new Validators();

            if (account == null)
            {
                return "Account not found locally. Please ensure the account specified is stored locally.";
            }
            else
            {
                var sTreiAcct = StateData.GetSpecificAccountStateTrei(account.Address);

                if (sTreiAcct == null)
                {
                    return "Account not found in the State Trei. Please send funds to desired account and wait for at least 1 confirm.";
                }
                if (sTreiAcct != null && sTreiAcct.Balance < ValidatorRequiredAmount())
                {
                    return $"Account Found, but does not meet the minimum of {ValidatorRequiredAmount()} VFX. Please send funds to get account balance to {Globals.ValidatorRequiredRBX} RBX.";
                }
                if (!string.IsNullOrWhiteSpace(uName) && UniqueNameCheck(uName) == false)
                {
                    return "Unique name has already been taken. Please choose another.";
                }
                if (sTreiAcct != null && sTreiAcct.Balance >= ValidatorRequiredAmount())
                {
                    //validate account with signature check
                    var signature = SignatureService.CreateSignature(account.Address, AccountData.GetPrivateKey(account), account.PublicKey);

                    var verifySig = SignatureService.VerifySignature(account.Address, account.Address, signature);

                    if (verifySig == false)
                    {
                        return "Signature check has failed. Please provide correct private key for public address: " + account.Address;
                    }

                    //need to request validator list from someone. 

                    var accounts = AccountData.GetAccounts();
                    var IsThereValidator = accounts.FindOne(x => x.IsValidating == true);
                    if (IsThereValidator != null)
                    {
                        return "This wallet already has a validator active on it. You can only have 1 validator active per wallet: " + IsThereValidator.Address;
                    }

                    var validatorTable = Validators.Validator.GetAll();

                    var validatorCount = validatorTable.Query().Where(x => x.NodeIP != "SELF").Count();
                    if (validatorCount > 0)
                    {
                        return "Account is already a validator";
                    }
                    else
                    {

                        //add total num of validators to block
                        validator.NodeIP = "SELF"; //this is as new as other users will fill this in once connected
                        validator.Amount = account.Balance;
                        validator.Address = account.Address;
                        validator.EligibleBlockStart = -1;
                        validator.UniqueName = uName == "" ? Guid.NewGuid().ToString() : uName;
                        validator.IsActive = true;
                        validator.Signature = signature;
                        validator.FailCount = 0;
                        validator.Position = validatorTable.FindAll().Count() + 1;
                        validator.NodeReferenceId = BlockchainData.ChainRef;
                        validator.WalletVersion = Globals.CLIVersion;
                        validator.LastChecked = DateTime.UtcNow;

                        validatorTable.InsertSafe(validator);

                        account.IsValidating = true;
                        var accountTable = AccountData.GetAccounts();
                        var saveResult = accountTable.UpdateSafe(account);

                        Globals.ValidatorAddress = validator.Address;
                        Globals.ValidatorPublicKey = account.PublicKey;
                        ValidatingAgain(); // announce as usual

                        output = "Account found and activated as a validator! Thank you for service to the network!";

                        _ = StartupValidatorProcess();

                    }
                }
                else
                {
                    return "Insufficient balance to validate.";
                }
            }

            return output;
        }

        #region Block Height Check
        public static async Task BlockHeightCheckLoop()
        {
            while (true)
            {
                try
                {
                    // As Program.BlockHeightCheck: with no validator peer the stall watchdog still runs.
                    if (!Globals.ValidatorNodes.Any())
                    {
                        await ChainProgressWatchdog.NoPeersTickAsync(ChainProgressWatchdog.NoValidatorPeers, "ValidatorService.BlockHeightCheck", "validator");
                        await Task.Delay(1000);
                        continue;
                    }
                    ChainProgressWatchdog.PeersSeen(ChainProgressWatchdog.NoValidatorPeers);

                    await P2PValidatorClient.UpdateNodeHeights();

                    var maxHeight = Globals.ValidatorNodes.Values.Select(x => x.NodeHeight).OrderByDescending(x => x).FirstOrDefault();
                    if (maxHeight > Globals.LastBlock.Height)
                    {
                        P2PValidatorClient.UpdateMaxHeight(maxHeight);
                        _ = BlockDownloadService.GetAllBlocks();
                    }
                    else
                        P2PValidatorClient.UpdateMaxHeight(maxHeight);

                    // As Program.BlockHeightCheck: lag against a height at least two peers report.
                    var behindBelow = P2PClient.BehindBelow(Globals.ValidatorNodes.Values.Select(x => x.NodeHeight));

                    foreach (var node in Globals.ValidatorNodes.Values)
                    {
                        if (node.NodeHeight < behindBelow)
                        {
                            // CHURN-FIX: cooldown the evicted validator so ConnectToValidators does not
                            // rebuild the same SignalR connection on its next pass.
                            PeerConnectionBackoff.MarkLagEvicted(node.NodeIP, probeFailed: node.NodeHeight < 0, node.NodeHeight);
                            await P2PValidatorClient.RemoveNode(node);
                        }
                    }

                    // Wave 5: hash-based fork detection for validators (previously height-only).
                    _ = ForkDetectionService.CheckAsync("ValidatorService.BlockHeightCheck");

                    // WATCHDOG (Sep 2026): height-delta stall alarm — see ChainProgressWatchdog.
                    _ = ChainProgressWatchdog.TickAsync("ValidatorService.BlockHeightCheck");

                    //Removing for now, but might be needed for validators
                    //if(Globals.BlockCasterNodes.Any())
                    //{
                    //    var maxBCHeight = Globals.BlockCasterNodes.Values.Select(x => x.NodeHeight).OrderByDescending(x => x).FirstOrDefault();
                    //    if (maxHeight > Globals.LastBlock.Height)
                    //    {
                    //        P2PValidatorClient.UpdateMaxHeight(maxHeight);
                    //        _ = BlockDownloadService.GetAllBlocks();
                    //    }
                    //}

                }
                catch { }

                await Task.Delay(10000);
            }
        }

        #endregion

    }
}
