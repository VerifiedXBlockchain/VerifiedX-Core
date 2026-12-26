global using VerifiedXCore.Extensions;

using VerifiedXCore.Commands;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.P2P;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Spectre.Console.Rendering;
using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Security.Cryptography.X509Certificates;
using System.Security.Cryptography;
using System.Runtime.InteropServices;
using Spectre.Console;
using System.Security.AccessControl;
using System.Net.Sockets;
using System.Net.Http;
using System.Security.Principal;
using System.Runtime.Intrinsics.Arm;
using System.Reflection;
using VerifiedXCore.DST;
using VerifiedXCore.Engines;
using VerifiedXCore.Config;
using VerifiedXCore.Privacy;
using VerifiedXCore.Bitcoin.Utilities;
using VerifiedXCore.Bitcoin.Integrations;
using ElmahCore.Mvc;
using ElmahCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;


namespace VerifiedXCore
{
    class Program
    {
        #region Main
        static async Task Main(string[] args)
        {
            VerifiedXCore.Trillium.ContractOutput.Install();
            bool keslog = false;
            bool signalrLog = false;
            bool runSingleRequest = false;
            bool skipStateSync = false;
            bool startGUI = false;
            bool headlessMode = false;
            long? revertToHeight = null;
            bool rebuildStateRequested = false;

            var argList = args.ToList();
            // Exact "snapshot" = cold chain DB checkpoint + copy under the DB folder (excludes wallet DBs).
            // Use "snapshot=0" / "snapshot=1" for the optional remote snapshot download flow.
            bool coldChainSnapshot = argList.Exists(x => string.Equals(x?.Trim(), "snapshot", StringComparison.OrdinalIgnoreCase));
            //force culture info to US
            var culture = CultureInfo.GetCultureInfo("en-US");
            if (Thread.CurrentThread.CurrentCulture.Name != "en-US")
            {
                CultureInfo.DefaultThreadCurrentCulture = culture;
                CultureInfo.DefaultThreadCurrentUICulture = culture;

                Thread.CurrentThread.CurrentCulture = culture;
                Thread.CurrentThread.CurrentUICulture = culture;
            }

            var httpClientBuilder = Host.CreateDefaultBuilder(args)
                     .ConfigureServices(services =>
                     {
                         services.AddNodeHttpClients();
                         services.AddTransient<HttpService>();
                     })
                     .Build();

            await httpClientBuilder.StartAsync();
            Globals.HttpClientFactory = httpClientBuilder.Services.GetRequiredService<HttpService>().HttpClientFactory();

            if (argList.Count() > 0)
            {
                if (argList.Any(x => x.ToLower() == "testnet"))
                {
                    Globals.IsTestNet = true;
                }
                // Check for warden mode BEFORE any other processing
                if (argList.Any(x => x.ToLower() == "warden"))
                {
                    Console.WriteLine("Warden Mode - On");
                    _ = WardenService.StartWarden(args);
                    await Task.Delay(-1); // Keep warden running
                    return;
                }
            }

            if (argList.Count() > 0)
            {
                argList.ForEach(x =>
                {
                    var argC = x.ToLower();
                    if (argC == "testnet")
                    {
                        //Launch testnet
                        Globals.IsTestNet = true;
                    }
                    if (argC == "warden_monitoring")
                    {
                        Globals.IsWardenMonitoring = true;
                    }
                });
            }


            NodeShutdown.HandleSignals();

            // Start monitoring service if warden_monitoring is enabled
            if (Globals.IsWardenMonitoring)
            {
                MonitoringService.Start();
                LogUtility.Log("Warden monitoring service started", "Program.Main()");
            }

            //////////////////////////////Forced Testnet//////////////////////////////
            Globals.IsTestNet = true;
            //////////////////////////////////////////////////////////////////////////

            Globals.ApplyNetworkHeights(); // every per-network activation height, in one place (the Warden calls it too)

            //Perform network time sync
            _ = NetworkTimeService.Run();
            _ = VersionControlService.RunVersionControl();
            // Phase E: cooperative seed bootstrap coordination (no-op on non-seed nodes)
            BootstrapCoordinationService.Start();
            // Wave 6: cert enforcement + record era are armed automatically by the genesis
            // membership record — minted by the seeds at the coordinated restart's bootstrap
            // agreement, adopted by everyone else. No constant, no config (see CasterMembershipStore).

            await Task.Delay(800);

            bool valEncryptCheck = false;
            string? valEncryptAddr = "";

            var isRestarted = Environment.GetEnvironmentVariable("VFX-Restart", EnvironmentVariableTarget.User);
            var isUpdated = Environment.GetEnvironmentVariable("VFX-Updated", EnvironmentVariableTarget.User);
            if (int.TryParse(isRestarted, out var before) && before > 0)
            {
                Console.WriteLine("Restarted Detected!");
                Environment.SetEnvironmentVariable("VFX-Restart", null, EnvironmentVariableTarget.User);
                // Longer than the one before can take to end. The port below is not enough: which one the node uses is not read yet.
                if (before > 1) NodeShutdown.WaitForTheOneBefore(before, NodeShutdown.HardLimit + TimeSpan.FromSeconds(30)); // 1: an older build's value
                bool exit = false;
                while(!exit)
                {
                    using (TcpClient tcpClient = new TcpClient())
                    {
                        try
                        {
                            var port = Globals.Port;
                            tcpClient.Connect("127.0.0.1", port);
                            //LogUtility.Log($"CLI Already Running on port {port}. Closing new instance.", "StartupService.AnotherInstanceCheck()");
                            //Environment.Exit(0);
                        }
                        catch (Exception)
                        {
                            exit = true;
                            ConsoleWriterService.Output("Application Starting...");
                        }
                    }
                    await Task.Delay(400);
                }
            }
            if (isUpdated == "1")
            {
                Console.WriteLine("Update Detected!");
                await VersionControlService.DeleteOldFiles();
                Environment.SetEnvironmentVariable("VFX-Updated", null, EnvironmentVariableTarget.User);
            }

            //to enable again right click the cmd -> Properties -> check Quick Edit 
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                WindowsUtilities.DisableConsoleQuickEdit.Go();

            Globals.BuildVer = WalletVersionUtility.GetBuildVersion();

            _ = NFTAssetFileUtility.GeneratevBTCDefaultLogo();

            Globals.CLIVersion = $"{Globals.MajorVer}.{Globals.MinorVer}.{Globals.RevisionVer}.{WalletVersionUtility.GetBuildVersion()}-beta";

            var logCLIVer = Globals.CLIVersion;
            
            if (argList.Count() > 0)
            {
                Globals.StartArguments = args.ToStringFromArray();//store for later in case of update restart.

                argList.ForEach(arg => VerifiedXCore.Utilities.SafeTask.Forget(new Func<string, Task>(async x =>
                {
                    var argC = x.ToLower();
                    if(argC.Contains("headless"))
                    {
                        Console.WriteLine("Headless Mode - On");
                        headlessMode = true;
                        Globals.HeadlessMode = true;
                        Globals.StopConsoleOutput = true;
                        Globals.StopValConsoleOutput = true;
                    }
                    if(argC == "version")
                    {
                        Console.WriteLine(Globals.CLIVersion);
                        runSingleRequest = true;
                    }
                    if (argC == "testnet")
                    {
                        //Launch testnet
                        Globals.IsTestNet = true;
                    }
                    if (argC == "startgui")
                    {
                        startGUI = true;
                    }
                    if (argC == "stunmessages")
                    {
                        Globals.ShowSTUNMessagesInConsole = true;
                    }
                    if (argC == "stunport")
                    {
                        var stunPortSplit = argC.Split(new char[] { '=' });
                        var convRes = int.TryParse(stunPortSplit[1], out var result);
                        var stunPort = convRes ? result : Globals.IsTestNet ? 13340 : 3340;
                        Globals.SelfSTUNPort = stunPort;
                    }
                    if (argC.Contains("stunservers"))
                    {
                        var stunSplit = argC.Split(new char[] { '=' });
                        var stunServers = stunSplit[1].Split(',');
                        foreach (var server in stunServers)
                        {
                            Globals.STUNServers.Add(new StunServer { ServerIPPort = server, Group = 999, IsNetwork = false });
                        }
                    }
                    if (argC == "gui")
                    {
                        Globals.GUI = true;
                    }
                    if(argC == "blockv2")
                    {
                        Globals.UseV2BlockDownload = true;
                    }
                    if (argC == "unsafe")
                    {
                        Globals.RunUnsafeCode = true;
                    }
                    if (argC == "skip")
                    {
                        skipStateSync = true;
                    }
                    if (StartArgs.TryGetValue(x, "encpass", out var encPassword))
                    {
                        Globals.EncryptPassword = encPassword.ToSecureString();
                    }
                    if(argC.Contains("openapi"))
                    {
                        Globals.OpenAPI = true;
                    }
                    if (argC.Contains("basic"))
                    {
                        Globals.BasicCLI = true;//give previous session time to close.
                    }
                    if (argC.Contains("updating"))
                    {
                        await Task.Delay(5000);//give previous session time to close.
                    }
                    if (StartArgs.TryGetValue(x, "apitoken", out var apiToken))
                    {
                        Globals.APIToken = apiToken.ToSecureString();
                    }
                    if(argC.Contains("blockseedcalls"))
                    {
                        Globals.BlockSeedCalls = true;
                    }
                    if (argC.StartsWith("revertblock="))
                    {
                        var revertParts = argC.Split('=', 2);
                        if (revertParts.Length == 2 && long.TryParse(revertParts[1], out var revertHeight) && revertHeight >= 0)
                        {
                            revertToHeight = revertHeight;
                            Console.WriteLine($"[REVERT] Will revert chain to height {revertToHeight} after DB initialization.");
                        }
                    }
                    if (argC == "rebuildstate")
                    {
                        // Explicit operator opt-in to a full genesis state replay (ResetTreis).
                        // This is the ONLY way the multi-hour rebuild can run — it is never
                        // triggered automatically.
                        rebuildStateRequested = true;
                        Console.WriteLine($"[REBUILD] Manual full state rebuild (rebuildstate) requested.");
                    }
                    if(argC.Contains("ipaddress"))
                    {
                        var ipSplit = argC.Split(new char[] { '=' });
                        Globals.ReportedIP = ipSplit[1];
                        Globals.ReportedIPManuallySet = true;
                        Globals.ReportedIPs.TryAdd(Globals.ReportedIP, 99999);
                    }
                    if(argC.Contains("keslog"))
                    {
                        keslog = true;
                    }
                    if (argC.Contains("signalrlog"))
                    {
                        signalrLog = true;
                    }
                    if (argC.StartsWith("snapshot=", StringComparison.OrdinalIgnoreCase))
                    {
                        var snapshot = argC.Split(new char[] { '=' }, 2);
                        if (snapshot.Length < 2)
                            return;
                        var response = snapshot[1];
                        if (response == "0")
                        {
                            await SnapshotService.RunSnapshot();
                        }
                        if (response == "1")
                        {
                            AnsiConsole.MarkupLine($"You have added the snapshot param. Do you want to download snapshot? ([green]'y'[/] for [green]yes[/] and [red]'n'[/] for [red]no[/])");
                            AnsiConsole.MarkupLine($"[yellow]Please note this will completely wipe out your database folder. Please make sure you have your private keys backed up.[/])");
                            var snapshotResponse = Console.ReadLine();
                            if (!string.IsNullOrEmpty(snapshotResponse))
                            {
                                if (snapshotResponse == "y")
                                {
                                    await SnapshotService.RunSnapshot();
                                }
                                else
                                {
                                    Console.WriteLine("Snapshot Cancelled.");
                                }
                            }
                        }
                    }
                })(arg), "Program.Main arguments"));
            }

            if(runSingleRequest)
            {
                Console.WriteLine("Press 'Enter' to exit...");
                var exit = Console.ReadLine();
                Environment.Exit(0);
            }

            Globals.Platform = PlatformUtility.GetPlatform();
            Globals.SystemMemory = MemoryService.GetTotalMemory();

            Config.Config.EstablishConfigFile();
            Config.Config.EstablishABLFile();
            var config = Config.Config.ReadConfigFile();
            var configMismatch = Config.Config.TestnetConfigMismatch(config);
            if (configMismatch != null)
            {
                Console.WriteLine(configMismatch);
                ErrorLogUtility.LogError(configMismatch, "Config.TestnetConfigMismatch()");
                Environment.Exit(1);
            }
            Config.Config.ProcessConfig(config);
            if (argList.Any(x => string.Equals(x?.Trim(), "casterlog", StringComparison.OrdinalIgnoreCase)))
                Globals.CasterLogEnabled = true;
            Config.Config.ProcessABL();

            _ = Task.Run(LogUtility.LogLoop);

            // Run startup IP check (validates IP is configured; port checks happen later after servers start)
            ValidatorPortCheckService.RunStartupIPCheck();

            LogUtility.Log(logCLIVer, "Main", true);
            LogUtility.Log($"VFX Wallet - {logCLIVer}", "Main");

            SCLogUtility.Log(logCLIVer, "Main", true);

            SCLogUtility.Log($"VFX NFT ver. - {logCLIVer}", "Main");

            APILogUtility.Log(logCLIVer, "Main", true);

            APILogUtility.Log($"VFX API ver. - {logCLIVer}", "Main");

            StartupService.AnotherInstanceCheck(); //checks for another instance

            if (coldChainSnapshot)
                await LocalDbSnapshotService.CreateChainSnapshotAsync();

            StartupService.StartupDatabase();// initializes databases
            StoreCheckpoint.StartTimer(); // before anything is rebuilt or restored: a log writer that dies then is seen

            if (Globals.VBTCDefaultAssetOnly)
                _ = NFTAssetFileUtility.AssociateDefaultVBTCLogosForExistingContracts(); //associates default logo with existing vBTC V2 contracts (no beacons)

            _ = Bitcoin.Services.VBTCService.BackfillLocalVBTCContracts(); //creates missing local vBTC V2 records for contracts local accounts own or hold balances on (in the background, a step at a time)

            _ = Task.Run(Bitcoin.Attestation.BtcLegacyFreeze.KeepReadAheadAsync); // the code that tells whether a vault is frozen, read before a block asks

            // Fund-loss audit item 1: the shielded pool supply is consensus state from PrivateTxSupplyRulesHeight, so the
            // privacy store is rebuilt from the chain once per database folder (synchronous, before networking).
            await PrivacyDbRebuildService.EnsureRebuiltOnceAtStartupAsync();

            // PLONK params: the cached file or a download, hash-verified, loaded into the native library; retried until it
            // succeeds. In the background, except when the proof rules are active or within about a day of the stored tip:
            // then the node waits for them, because one that takes blocks before it can verify refuses the first block
            // that carries a private transaction. (The stored tip, read from the block store: Globals.LastBlock is not
            // loaded yet at this point.)
            var plonkLoad = Task.Run(() => PLONKSetup.EnsureLoadedAsync());
            if (PrivacyEpoch.MustLoadParamsBeforeStart(BlockchainData.GetHeight()))
            {
                Console.WriteLine("PLONK parameters: the proof rules are active or near; loading them before start (about a minute; longer on the first run, which downloads ~400 MB)...");
                await Task.WhenAny(plonkLoad, Task.Delay(TimeSpan.FromMinutes(45)));
                if (!plonkLoad.IsCompleted || !plonkLoad.Result)
                {
                    Console.WriteLine("PLONK parameters are NOT loaded. Continuing; private transactions are refused until they load (retrying in the background).");
                    ErrorLogUtility.LogError("PLONK parameters were not loaded before start although the proof rules are active or near.", "Program.Main()");
                }
            }

            // Fund-loss audit item 4: once the node is at the network's height, every FROST key share still filed under a
            // pre-NEW-26 session id is filed under the one vault that carries its group key (background; waits for sync).
            _ = Bitcoin.FROST.FrostKeyShareBinding.RunOnceWhenSyncedAsync();
            _ = Task.Run(() => Bitcoin.FROST.VaultKeyDirectory.KeepReadingAsync()); // the vaults that carry a key, a step at a time, once that or a signing asks

            // FROST FFI: Verify native library presence and full functionality (background — non-blocking)
            _ = Task.Run(() =>
            {
                try
                {
                    var frostResult = FrostFFICheckUtility.RunFullCheck();
                    Globals.FrostFFIAvailable = frostResult.AllChecksPassed;
                    Globals.FrostFFIVersion = frostResult.LibraryVersion;
                    Globals.FrostFFICheckSummary = frostResult.Summary;
                    Bitcoin.FROST.FrostLibraryGate.CheckFinished();
                    LogUtility.Log(frostResult.Summary, "FrostFFICheck");
                    if (frostResult.AllChecksPassed)
                    {
                        Console.WriteLine($"[FROST FFI] Health check PASSED — all functions verified (v{frostResult.LibraryVersion})");
                    }
                    else
                    {
                        Console.WriteLine("[FROST FFI] Health check FAILED — see logs for details");
                        ErrorLogUtility.LogError($"FROST FFI check failed: {string.Join("; ", frostResult.Errors)}", "FrostFFICheck");
                        Bitcoin.FROST.FrostLibraryGate.ReportCheckFailed(string.Join("; ", frostResult.Errors));
                    }
                }
                catch (Exception ex)
                {
                    Globals.FrostFFIAvailable = false;
                    Globals.FrostFFICheckSummary = $"FROST FFI check error: {ex.Message}";
                    Bitcoin.FROST.FrostLibraryGate.CheckFinished();
                    ErrorLogUtility.LogError($"FROST FFI check error: {ex}", "FrostFFICheck");
                    Console.WriteLine($"[FROST FFI] Health check ERROR: {ex.Message}");
                    Bitcoin.FROST.FrostLibraryGate.ReportCheckFailed(ex.Message);
                }
            });

            StoreCheckpoint.All(); //checkpoints db log files

            // A fast rollback that stopped after removing evidence rows and before removing its blocks: the rows go back and
            // the node is flagged, before a revert or rebuild below and before any block is taken or made.
            BlockRollbackUtility.RepairInterruptedEvidenceRollback();

            // STARTUP REVERT: If revertblock=N was passed, revert chain + state to height N.
            // Snapshot restore handles block deletion itself, so nothing is destroyed unless
            // recovery to the target is actually possible. A revert below every snapshot slot is
            // REFUSED unless the operator also passes `rebuildstate` (explicit opt-in to the
            // multi-hour genesis replay) — this prevents an out-of-range target from deleting
            // millions of blocks with no fast way back.
            if (revertToHeight.HasValue)
            {
                Console.WriteLine($"[REVERT] Reverting chain to height {revertToHeight.Value}...");
                try
                {
                    // Both ways delete the blocks above: what this validator signed for in them is held first, or nothing is done.
                    var notHeld = rebuildStateRequested || SnapshotRestoreUtility.SlotFor(revertToHeight.Value) != null ? SnapshotRestoreUtility.NotHeldAbove(revertToHeight.Value) : null;
                    var reverted = notHeld == null && await SnapshotRestoreUtility.TryRestoreAsync(revertToHeight.Value, askedByOperator: true);
                    if (notHeld != null)
                    {
                        Console.WriteLine($"[REVERT] REFUSED: the withdrawal requests and vault re-keys in the blocks above {revertToHeight.Value} that this validator signed for could not be saved ({notHeld}).");
                        Console.WriteLine($"[REVERT] Nothing was deleted. Check that the disk is healthy and not full, then restart with the same arguments.");
                    }
                    else if (reverted)
                    {
                        // Trim blockchain headers to match the reverted block store.
                        var revertBlockchain = Blockchain.GetBlockchain();
                        var deletedHeaders = revertBlockchain?.DeleteManySafe(x => x.Height > revertToHeight.Value) ?? 0;
                        StoreCheckpoint.Require(DbContext.DB_Blockchain, StoreCheckpoint.RepairWait);

                        Console.WriteLine($"[REVERT] State restored from snapshot at height {revertToHeight.Value} ({deletedHeaders} header(s) trimmed). Continuing normal startup...");
                    }
                    else if (rebuildStateRequested)
                    {
                        Console.WriteLine($"[REVERT] No snapshot covers height {revertToHeight.Value} — rebuildstate passed, running full revert + genesis replay...");
                        StateTreiStatusService.SetRebuildStarted(); // before the blocks go: a crash from here on leaves the node stopped

                        var revertBlocks = Block.GetBlocks();
                        var deletedBlocks = revertBlocks.DeleteManySafe(x => x.Height > revertToHeight.Value);
                        StoreCheckpoint.Require(DbContext.DB, StoreCheckpoint.RepairWait);

                        var revertBlockchain = Blockchain.GetBlockchain();
                        var deletedHeaders = revertBlockchain?.DeleteManySafe(x => x.Height > revertToHeight.Value) ?? 0;
                        StoreCheckpoint.Require(DbContext.DB_Blockchain, StoreCheckpoint.RepairWait);

                        Console.WriteLine($"[REVERT] Deleted {deletedBlocks} block(s) and {deletedHeaders} header(s) above height {revertToHeight.Value}. Rebuilding state from genesis (this may take a long time)...");
                        var resetResult = await BlockRollbackUtility.ResetTreis();
                        Console.WriteLine($"[REVERT] State rebuild {(resetResult ? "succeeded" : "FAILED")}. Continuing normal startup...");
                    }
                    else
                    {
                        if (SnapshotRestoreUtility.StateDestroyedByFailedRestore)
                        {
                            Console.WriteLine($"[REVERT] The snapshot restore to {revertToHeight.Value} failed after wiping the state. This node will not validate blocks.");
                            Console.WriteLine($"[REVERT] To rebuild it and complete the revert,");
                        }
                        else
                        {
                            Console.WriteLine($"[REVERT] REFUSED: no snapshot slot covers height {revertToHeight.Value} and rebuildstate was not passed.");
                            Console.WriteLine($"[REVERT] Nothing was deleted. To force a full revert + genesis state replay (can take an hour or more),");
                        }
                        Console.WriteLine($"[REVERT] restart with BOTH arguments: revertblock={revertToHeight.Value} rebuildstate");
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[REVERT] ERROR during revert: {ex.Message}");
                    Console.WriteLine($"[REVERT] The node may be in an inconsistent state. Consider using snapshot recovery.");
                }
            }
            else if (rebuildStateRequested)
            {
                // Standalone manual rebuild — the only remaining entry point to ResetTreis.
                Console.WriteLine($"[REBUILD] Running operator-requested full state rebuild (ResetTreis)...");
                var resetResult = await BlockRollbackUtility.ResetTreis();
                Console.WriteLine($"[REBUILD] State rebuild {(resetResult ? "succeeded" : "FAILED")}. Continuing normal startup...");
            }

            await VFXLogging.ClearElmah();
            StartupService.SetBlockHeight(); //sets current block height
            StartupService.SetLastBlock(); //puts last known block into memory
            // Heal an empty consensus-read withdrawal store from chain data (fire-and-forget;
            // merge-only and idempotent, so it is safe alongside live block processing).
            _ = VerifiedXCore.Bitcoin.Services.VBTCWithdrawalStoreRebuildService.MaybeAutoRebuildOnStartupAsync();
            StartupService.StartupMemBlocks(); //puts 400 blocks into memory (height, hash)
            StartupService.StartupMemMultiTransfer();
            StartupService.StartupBlockHashes();
            StartupService.PopulateTokenDictionary();

            StartupService.SetBlockchainChainRef(); // sets blockchain reference id
            StartupService.CheckBlockRefVerToDb(); //checks check ID
            StartupService.HDWalletCheck();// checks for HD wallet
            StartupService.EncryptedWalletCheck(); //checks if wallet is encrypted
            VerifiedXCore.Bitcoin.Services.BitcoinKeystore.SealPlaintextAccountsIfUnlocked(); // VX-13: e.g. started with encpass=
            VerifiedXCore.Bitcoin.FROST.Models.FrostValidatorKeyStore.SealPlaintextSharesIfUnlocked(); // FROST key shares follow the wallet too
            VerifiedXCore.Services.WalletEncryptionService.RewrapLegacyKeystoresIfUnlocked(); // VX-14: legacy keystore wraps -> KDF-based

            // Security-audit replay precondition (VX-01/VX-02 ship ungated): scan every stored block
            // with the new consensus predicates, write a report, and exit before any networking.
            if (argList.Any(a => a.ToLower() == "auditreplayscan"))
            {
                Console.WriteLine("Running security-audit replay scan (VX-01, VX-02) over the local chain...");
                var reportPath = AuditReplayScanService.RunAndWriteReport();
                Console.WriteLine($"Report written: {reportPath}");
                Console.WriteLine(File.ReadLines(reportPath).FirstOrDefault(l => l.StartsWith("RESULT:")) ?? "");
                Environment.Exit(0);
            }

            SeedNodeService.SeedNodes(); //adds nodes to initial find blocks
            SeedNodeService.SeedBench(); //seeds adj bench
            await StartupService.GetArbiters();
            await BadTransaction.PopulateBadTXList(); //adds bad txs to ignore
            await WalletService.BalanceRectify(); //checks balance local against state

            Globals.V3Height = Globals.IsTestNet == true ? 0 : (int)Globals.V3Height;

            Globals.BlockLock = Globals.IsTestNet ? 0 : Globals.BlockLock;

            //uncomment to create genesis block
            //await BlockchainData.InitializeChain();

            StartupService.SetValidator();
            StartupService.ArbiterCheck();

            //To update this go to project -> right click properties -> go To debug -> general -> open debug launch profiles
            if (args.Length != 0)
            {
                argList.ForEach(arg => VerifiedXCore.Utilities.SafeTask.Forget(new Func<string, Task>(async x =>
                {
                    var argC = x.ToLower();
                    if (argC == "enableapi")
                    {
                        Startup.APIEnabled = true; //api disabled by default
                    }
                    if (argC == "logmemory")
                    {
                        Globals.LogMemory = true;
                    }
                    if (argC == "stun")
                    {
                        Globals.SelfSTUNServer = true;
                    }
                    if (argC == "testurl")
                    {
                        //Launch testnet
                        Globals.TestURL = true;
                    }
                    if (argC == "gui")
                    {
                        Explorers.PopulateExplorerDictionary();
                        _ = NodeFinder.GetNode();
                        _ = Bitcoin.Bitcoin.AccountCheck();
                        _ = Bitcoin.Bitcoin.ElectrumXRun();
                    }
                    if (argC.Contains("privkey"))
                    {
                        try
                        {
                            var keySplit = argC.Split(new char[] { '=' });
                            var privateKey = keySplit[1];
                            // VX-11: add the "legacykey" argument to force the pre-fix derivation.
                            var account = await AccountData.RestoreAccount(privateKey, legacy: argList.Exists(a => a.ToLower() == "legacykey"));
                            if (account != null && !string.IsNullOrEmpty(account.Address)) // NEW-01 (follow-up): null when refused
                            {
                                ConsoleWriterService.Output("Account Loaded: " + account.Address);

                                if (argList.Exists(x => x.ToLower() == "start-validator"))
                                {
                                    var name = argList.Where(x => x.ToLower().Contains("validator-name=")).FirstOrDefault();
                                    if(name != null)
                                    {
                                        if(string.IsNullOrEmpty(Globals.ValidatorAddress))
                                        {
                                            var nameSplit = name.Split(new char[] { '=' });
                                            var validatorName = nameSplit[1];
                                            var validatorAddress = account.Address;
                                            var accountDB = AccountData.GetAccounts();
                                            var accountRec = accountDB.Query().Where(x => x.Address == account.Address).FirstOrDefault();

                                            var valResult = await ValidatorService.StartValidating(accountRec, validatorName, true);
                                            Console.WriteLine(valResult);

                                            await Task.Delay(1000);
                                        }
                                        else
                                        {
                                            Console.WriteLine($"Validator Active: {Globals.ValidatorAddress}");
                                        }
                                        
                                    }
                                    else
                                    {
                                        Console.WriteLine("Error: 'start-validator' was present, but no name was entered");
                                    }
                                    
                                }
                            }
                        }
                        catch (KeyNotSavedException ex) { ConsoleWriterService.Output(ex.Message); }
                        catch (Exception ex)
                        {
                            //bad key
                        }
                    }
                })(arg), "Program.Main arguments"));
            }

            if (!string.IsNullOrWhiteSpace(Globals.ConfigValidator))
            {
                StartupService.SetConfigValidator();
            }

            //deprecate in v5.0.1 or greater
            StartupService.SetAdjudicatorAddresses();
            //deprecate in v5.0.1 or greater
            Signer.UpdateSigningAddresses();

            if (Globals.IsWalletEncrypted && !string.IsNullOrEmpty(Globals.ValidatorAddress) && !Globals.GUI)
            {
                StartupService.EncryptedPasswordEntry();
            }

            if (Globals.IsWalletEncrypted && Globals.AdjudicateAccount != null && !Globals.GUI)
            {
                StartupService.EncryptedPasswordEntryAdj();
            }

            if (Globals.IsWalletEncrypted && Globals.AdjudicateAccount != null && Globals.GUI)
            {
                Globals.GUIPasswordNeeded = true;
            }

            if (Globals.IsWalletEncrypted && !string.IsNullOrEmpty(Globals.ValidatorAddress) && Globals.GUI)
            {
                Globals.GUIPasswordNeeded = true;
                valEncryptAddr = await ValidatorService.SuspendMasterNode();//investigate this and ensure startup happens after suspend
                valEncryptCheck = true;
            }

            await StartupService.RunSettingChecks(skipStateSync);
            // The checkpoint set hash, built whole from the state on disk before this node judges, votes on or signs anything:
            // after the check of the last stop, which marks a state a crash may have left for a rebuild, so that none is built
            // from that state and thrown away.
            VerifiedXCore.Services.CheckpointAccumulator.BuildAtStart();

            //This is for consensus start.

            //deprecate in v5.0.1 or greater
            //await StartupService.GetAdjudicatorPool();
            StartupService.DisplayValidatorAddress();
            StartupService.CheckForDuplicateBlocks();
            SlashBurnGateReadout.LogAtStartup(); // who would hold no role from SlashBurnHeight, as of the stored tip


            await StartupService.SetSelfBeacon();

            //deprecate in v5.0.1 or greater
            _ = Task.Run(P2PClient.UpdateMethodCodes);

            _ = Task.Run(StartupService.StartupPeers);
            
            await StartupService.ClearStaleMempool();

            StartupService.RunRules(); //rules for cleaning up wallet data.
            StartupService.ClearValidatorDups();

            StartupService.LoadBeacons();
            await StartupService.EstablishBeaconReference();

            //Removes validator record from DB_Peers as its now within the wallet.
            StartupService.ClearOldValidatorDups();

            Globals.ConnectionHistoryTimer = new Timer(connectionHistoryTimer_Elapsed); // 1 sec = 1000, 60 sec = 60000
            Globals.ConnectionHistoryTimer.Change(90000, 3 * 10 * 6000); //waits 1.5 minute, then runs every 3 minutes

            // HAL-11 Fix: Initialize validator registry cleanup timer
            Globals.ValidatorRegistryCleanupTimer = new Timer(validatorRegistryCleanupTimer_Elapsed);
            Globals.ValidatorRegistryCleanupTimer.Change(180000, 30 * 60 * 1000); //waits 3 minutes, then runs every 30 minutes

            // HAL-071 Fix: Start mempool cleanup service to prevent unbounded growth
            MempoolCleanupService.Start();
            CeremonyCleanupService.Start();

            MessageLocksCleanupService.Start();
            BroadcastTrackingCleanupService.Start();
            Bitcoin.Services.VBTCWithdrawalCleanupService.Start();
            Bitcoin.Services.VBTCDeferredCompletionService.Start();
            // A wallet's own vault creations and fee raises that a rewind removed go on the chain again.
            _ = Task.Run(Bitcoin.FROST.SignedRequestCarry.OwnLoop);

            // Base Bridge: Load configuration from environment variables
            Bitcoin.Services.BaseBridgeService.LoadConfig();
            // Each configured Base provider is asked for its chain id now; one on another chain is not read from.
            VerifiedXCore.Utilities.SafeTask.Forget(Bitcoin.Services.BaseRpc.CheckProvidersAtStartAsync(), "BaseRpc.CheckProvidersAtStartAsync");
            Bitcoin.Services.ValidatorEthKeyService.TryInitializeGlobalsValidatorBaseAddress();
            if (!string.IsNullOrEmpty(Globals.ValidatorBaseAddress))
            {
                LogUtility.Log($"[vBTC Bridge V2] Validator Base Address: {Globals.ValidatorBaseAddress}", "Program.Main()");
                Console.WriteLine($"[vBTC Bridge V2] Validator Base Address: {Globals.ValidatorBaseAddress}");
            }
            else
            {
                LogUtility.Log("[vBTC Bridge V2] No validator Base address derived (node may not be a validator).", "Program.Main()");
            }

            // Electrum health probe: every node, headless included (it used to start only in GUI mode or the
            // Bitcoin menu, so a headless validator never forgave a failed server).
            _ = Bitcoin.ElectrumX.ElectrumServerPool.StartHealthProbeLoop();

            // vBTC V2: Start deposit balance scan loop (scans owned contracts via Electrum)
            _ = Task.Run(Bitcoin.Services.VBTCService.VBTCV2BalanceScanLoop);

            // Base bridge-back: poll ExitBurned logs (burnForExit) and unlock VFX bridge locks
            _ = Task.Run(Bitcoin.Services.BaseBridgeExitWatchService.BridgeExitScanLoop);

            // VBTCb: casters collect validator mint attestations over HTTP (validators expose SignMintAttestation)
            // Caster attestation loop kept for backwards compatibility — but user nodes now handle minting directly via UserBridgeMintService.
            _ = Task.Run(Bitcoin.Services.BaseBridgeAttestationService.ProcessPendingAttestationsLoop);

            // VBTCb: a holder's node takes up again its own locks whose mint on Base stopped short (failed, or sent and not followed).
            _ = Task.Run(Bitcoin.Services.UserBridgeMintService.RecheckLoop);

            // vBTC.b: contract validators keep the Base contract's validator set in step with VFX (from BaseBridgeV4Height)
            _ = Task.Run(Bitcoin.Services.BaseValidatorSyncService.ValidatorSyncLoop);

            // Finality (from FinalityVoteHeight): seats vote on checkpoints; casters gather the votes into blocks.
            _ = Task.Run(Services.FinalityVoteService.VoteLoop);

            // The early end of a committee's term (from EarlyTermEndHeight): every node follows it, the electors sign it.
            _ = Task.Run(Services.TermEndService.RunAsync);

            // V2 Bridge: Caster consensus for burn exits
            _ = Task.Run(() => Bitcoin.Services.BurnExitConsensusService.ConsensusLoop(CancellationToken.None));

            // Bitcoin attestation: validators follow Bitcoin and sign reports. Idle before the observation height
            // and on a node that is not a validator.
            _ = Task.Run(() => Bitcoin.Attestation.BtcReportService.RunLoop(CancellationToken.None));
            // ... and sign the Bitcoin transaction consensus has pinned for a withdrawal from a vault they hold shares of.
            _ = Task.Run(() => Bitcoin.Attestation.BtcWithdrawalSigner.RunLoop(CancellationToken.None));
            _ = Task.Run(() => Bitcoin.Attestation.BtcVaultKeyService.RunLoop(CancellationToken.None)); // replaces vault keys that are due (plan 8.8)

            //API Port URL
            string url = !Globals.TestURL ? "http://*:" + Globals.APIPort : "https://*:" + Globals.APIPortSSL;
            //P2P Port URL
            string url2 = "http://*:" + Globals.Port;
            //Consensus Port URL

            Task? commandLoopTask = null;
            if (!headlessMode)
            {
                commandLoopTask = Task.Run(() => CommandLoop(url));
            }
            var commandLoopTask2 = Task.Run(() => CommandLoop2(url2));
            var commandLoopTask3 = Task.Run(() => CommandLoop3());

            while (Globals.StopAllTimers || Globals.BlocksDownloadSlim.CurrentCount == 0)
                await Task.Delay(20);

            bool useElmah = false;
            string dbPath = GetPathUtility.GetDatabasePath();
            //for web API using Kestrel
            // VX-03 (follow-up): never expose the wallet API on all interfaces without a credential.
            var openApiRefusal = ApiRequestGuard.EnforceOpenApiCredential();
            if (openApiRefusal != null)
            {
                Console.WriteLine(openApiRefusal);
                ErrorLogUtility.LogError(openApiRefusal, "Program.Main()");
            }

            // The operator's routes (validator API and signing server) take a request only with this node's operator token.
            if (VerifiedXCore.Utilities.OperatorRoutes.EnsureToken() is { } operatorTokenPath)
                LogUtility.Log($"Operator routes need the header {VerifiedXCore.Utilities.OperatorRoutes.TokenHeader} with the token in {operatorTokenPath}", "Program.Main()");

            var builder = Host.CreateDefaultBuilder(args)
                .ConfigureServices((context, services) => { 

                if(useElmah)
                    {
                        services.AddElmah<XmlFileErrorLog>(options =>
                        {
                            options.LogPath = Path.Combine(dbPath, "elmah.xml");
                        });
                    }
                })
                .ConfigureWebHostDefaults(webBuilder =>
                {
                    webBuilder.UseKestrel(options =>
                    {
                        if(Globals.OpenAPI)
                        {
                            options.ListenAnyIP(Globals.APIPort + 1, listenOption => { listenOption.UseHttps(GetSelfSignedCertificate()); });
                            options.ListenAnyIP(Globals.APIPort);
                        }
                        else
                        {
                            options.ListenLocalhost(Globals.APIPort + 1, listenOption => { listenOption.UseHttps(GetSelfSignedCertificate()); });
                            options.ListenLocalhost(Globals.APIPort);
                        }
                        
                    })
                    .UseStartup<Startup>()
                    //.UseUrls(new string[] {$"http://*:{Globals.APIPort}", $"https://*:{Globals.APIPort}" })
                    .ConfigureLogging(!keslog ? loggingBuilder => loggingBuilder.ClearProviders() : loggingBuilder => loggingBuilder.AddSimpleConsole());
                }).Build();

            //for p2p using signalr
            var builder2 = Host.CreateDefaultBuilder(args)
                .ConfigureWebHostDefaults(webBuilder =>
                {
                    webBuilder.UseKestrel()
                    .UseStartup<StartupP2P>()
                    .ConfigureLogging(!signalrLog ? loggingBuilder => loggingBuilder.ClearProviders() : loggingBuilder => loggingBuilder.AddSimpleConsole());
                    // The port of url2, on every interface, with the connections one source and all sources may hold.
                    webBuilder.ConfigureKestrel(options => P2PConnectionLimits.ConfigureKestrel(options, Globals.Port, P2PConnectionLimits.Server));
                });

            if (useElmah)
            {
                var errorLog = builder.Services.GetRequiredService<ErrorLog>();
                VFXLogging.Initialize(errorLog);
            }
            
            _ = builder.RunAsync();
            _ = builder2.RunConsoleAsync();

            StartupService.SetLastBlockchainPoint();

            if (!string.IsNullOrEmpty(Globals.ValidatorAddress))
            {
                var casterList = Globals.BlockCasters.ToList();
                if (casterList.Any())
                {
                    if (casterList.Exists(x => x.ValidatorAddress == Globals.ValidatorAddress))
                        Globals.IsBlockCaster = true;
                    else
                        Globals.IsBlockCaster = false;
                }

                _ = ValidatorService.StartupValidatorProcess();
                //while (!Globals.IsChainSynced)
                //{
                //    await Task.Delay(1000);
                //}
                //_ = Task.Run(() => { ValidatorService.StartValidatorServer(); });
                ////_ = ValidatorService.StartValidatorServer();
                //_ = ValidatorService.StartupValidators();
                //_ = Task.Run(ValidatorService.BlockHeightCheckLoop);
            }
            else if (!string.IsNullOrEmpty(VerifiedXCore.Bitcoin.FROST.FrostHolderIdentity.Current))
            {
                // Not validating, but holding a share of a recorded vault key: its holders must still sign (a replaced key's
                // sweep, withdrawals pinned under it) and vouch for what they signed, so the signing server runs for them.
                Globals.IsFrostValidator = true;
                _ = VerifiedXCore.Bitcoin.FROST.FrostServer.Start();
            }
            
            Globals.StopAllTimers = true;
            _ = Task.Run(BlockHeightCheckLoop);
            _ = StartupService.DownloadBlocksOnStart();

            //TODO need new validator running method
            //_ = Task.Run(ClientCallService.DoWorkV3);
            
            LogUtility.Log("Wallet Starting...", "Program:Before CheckLastBlock()");

            if (Globals.DatabaseCorruptionDetected == true)
            {
                while (true)
                {
                    Console.WriteLine("Please correct database corruption before continuing.");
                    var read = Console.ReadLine();
                }
            }

            if (Globals.ConnectToMother)
            {
                //connect to mother
                _ = StartupService.StartupMother();
            }

            if (valEncryptCheck && valEncryptAddr != null)
            {
                while (Globals.EncryptPassword.Length == 0)
                {
                    await Task.Delay(1000);
                }
                var accounts = AccountData.GetAccounts();
                var myAccount = accounts.FindOne(x => x.IsValidating == false && x.Address == valEncryptAddr);
                if (myAccount != null)
                {
                    myAccount.IsValidating = true;
                    accounts.UpdateSafe(myAccount);
                    Globals.ValidatorAddress = myAccount.Address;
                    Globals.ValidatorPublicKey = myAccount.PublicKey;
                    Globals.GUIPasswordNeeded = false;
                    LogUtility.Log("Validator Address set: " + Globals.ValidatorAddress, "StartupService:StartupPeers()");

                    // Derive Base address now that ValidatorAddress is set
                    Bitcoin.Services.ValidatorEthKeyService.TryInitializeGlobalsValidatorBaseAddress();
                    if (!string.IsNullOrEmpty(Globals.ValidatorBaseAddress))
                    {
                        LogUtility.Log($"[vBTC Bridge V2] Validator Base Address: {Globals.ValidatorBaseAddress}", "Program.Main()");
                        Console.WriteLine($"[vBTC Bridge V2] Validator Base Address: {Globals.ValidatorBaseAddress}");
                    }
                }
            }

            await TransactionData.UpdateWalletTXTask();

            _ = BanService.PeerBanUnbanService();
            _ = BeaconService.BeaconRunService();
            _ = SeedNodeService.Start();
            _ = SeedNodeService.CallToSeed();
            _ = FortisPoolService.PopulateFortisPoolCache();
            _ = MempoolBroadcastService.Run();
            _ = ValidatorMembershipPull.RunLoop();
            _ = EvidenceWatcher.RunAsync();

            //_ = ValidatorService.ValidatingMonitorService();

            _ = ValidatorService.GetActiveValidators();
            _ = ValidatorService.ValidatorCountRun();
            _ = DSTClient.Run();
            _ = StartupService.UpdateSCOwnership();
            _ = ReserveService.RunUnlockWipe();

            if (startGUI)
            {
                Process[] pname = Process.GetProcessesByName("VFXWallet");

                if(pname.Length == 0)
                {
                    Globals.GUIProcess = new Process();
                    Globals.GUIProcess.StartInfo = new ProcessStartInfo
                    {
                        FileName = @"C:\Program Files\VFXWallet\VFXWallet.exe",
                        Verb = "runas",
                        Arguments = Globals.IsTestNet ? "--testnet" : "",
                        WorkingDirectory = @"C:\Program Files\VFXWallet\"
                    };
                    Globals.GUIProcess.Start();
                }
            }

            var decShop = DecShop.GetMyDecShopInfo();
            if(decShop != null)
            {
                if(decShop.STUNServerGroup == 0)
                {
                    if(Globals.IsTestNet)
                    {
                        decShop.STUNServerGroup = 1;
                        await DecShop.SaveMyDecShopLocal(decShop);
                    }
                }
                if (!decShop.IsOffline)
                {
                    _ = AuctionEngine.StartBidProcessing();
                }
                _ = AuctionEngine.StartAuctioneer();
            }

            if (Globals.SelfSTUNServer)
                _ = Task.Run(() => { StartupService.StartDSTServer(); });//launching off the main thread.

            //deprecate in v5.0.1 or greater
            //if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            //    _ = WindowsUtilities.AdjAutoRestart();

            //if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            //    _ = LinuxUtilities.AdjAutoRestart();

            await Task.Delay(1000);

            var tasks = new Task[] {
                commandLoopTask2, //awaiting parameters
                commandLoopTask3//Beacon client/server
            };

            if (commandLoopTask != null)
            {
                tasks = new Task[] {
                commandLoopTask,
                commandLoopTask2, //awaiting parameters
                commandLoopTask3//Beacon client/server
            };
            }

            try
            {
                Process proc = Process.GetCurrentProcess();
                var workingSetMem = proc.WorkingSet64;
                Globals.StartMemory = Math.Round((decimal)workingSetMem / 1024 / 1024, 2);
                Globals.CurrentMemory = Math.Round((decimal)workingSetMem / 1024 / 1024, 2);
            }
            catch { }

            _ = MemoryService.Run();
            _ = MemoryService.RunGlobals();
            _ = MemoryLogService.Run();

            _ = ArbiterService.GetArbiterSigningAddress();
            
            await Task.WhenAll(tasks);

            await Task.Delay(-1);
            LogUtility.Log("Line Reached. Should not be reached Program.cs", "Program:Before Task.WaitAll(commandLoopTask, commandLoopTask2)");

        }

        #endregion

        #region Command Loops
        private static void CommandLoop(string url)
        {
            StartupService.StartupMenu();
            if (Globals.AdjudicateAccount == null)
                StartupService.MainMenu();

            while (true)
            {
                var command = Console.ReadLine();
                if (command == "/help" ||
                    command == "/menu" ||
                    command == "/info" ||
                    command == "/stopco" ||
                    command == "/unlock" ||
                    command == "/addpeer" ||
                    command == "/val" ||
                    command == "/mempool" ||
                    command == "/debug" ||
                    command == "1" ||
                    command == "5" ||
                    command == "6" ||
                    command == "7" ||
                    command == "/exit" ||
                    command == "/clear" ||
                    command == "/trillium")
                {
                    RunCommand(command);
                }
                else if (!string.IsNullOrWhiteSpace(Globals.WalletPassword))
                {
                    var now = DateTime.UtcNow;
                    if (Globals.AlwaysRequireWalletPassword == true)
                    {
                        Console.WriteLine("Please enter your wallet password");
                        var walletPass = Console.ReadLine();
                        var passCheck = Globals.WalletPassword.ToDecrypt(walletPass);
                        if (passCheck == walletPass && passCheck != "Fail")
                        {
                            //CLIWalletUnlockTime = DateTime.UtcNow.AddMinutes(WalletUnlockTime);
                            RunCommand(command);
                        }
                        else
                        {
                            Console.WriteLine("Incorrect password was entered.");
                        }

                    }
                    else if (now > Globals.CLIWalletUnlockTime && Globals.AlwaysRequireWalletPassword == false)
                    {
                        Console.WriteLine("Please enter your wallet password");
                        var walletPass = Console.ReadLine();
                        var passCheck = Globals.WalletPassword.ToDecrypt(walletPass);
                        if (passCheck == walletPass && passCheck != "Fail")
                        {
                            Globals.CLIWalletUnlockTime = DateTime.UtcNow.AddMinutes(Globals.WalletUnlockTime);
                            RunCommand(command);
                        }
                        else
                        {
                            Console.WriteLine("Incorrect password was entered.");
                        }
                    }
                    else
                    {
                        RunCommand(command);
                    }
                }
                else
                {
                    RunCommand(command);
                }

            }

        }

        private static void RunCommand(string? command) => VerifiedXCore.Utilities.SafeTask.Forget(RunCommandAsync(command), "Program.RunCommand");

        private static async Task RunCommandAsync(string? command)
        {
            if (!string.IsNullOrWhiteSpace(command))
            {
                string commandResult = "";
                if (NodeShutdown.Begun)
                {
                    Console.WriteLine("The node is closing.");
                    return;
                }
                try
                {
                    if (command.Contains(","))
                    {
                        var splitCommand = command.Split(',');
                        commandResult = await BaseCommand.ProcessCommand(splitCommand[0], splitCommand[1]);
                    }
                    else
                    {
                        commandResult = await BaseCommand.ProcessCommand(command);
                    }
                }
                catch (KeyNotSavedException ex) { commandResult = $"{ex.Message} Do not use its address."; }


                if (commandResult == "_EXIT")
                {
                    Console.WriteLine("Closing and Exiting Wallet Application.");
                    if (Globals.IsWardenMonitoring)
                        Console.WriteLine("Signaling warden to stop...");
                    // Use exit code 99 to signal intentional user exit to warden
                    await NodeShutdown.ExitAsync(Globals.IsWardenMonitoring ? 99 : 0, "exit command");
                }

                Console.WriteLine(commandResult);
            }
            else
            {
                Console.WriteLine("Please enter a command...");
            }
        }
        private static void CommandLoop2(string url)
        {
            //Console.ReadKey();
            _ = StartupService.StartArbiter();
        }

        private static void CommandLoop3()
        {
            _ = StartupService.StartBeacon();
        }

        #endregion

        #region Block Height Check
        private static async Task BlockHeightCheckLoop()
        {
            bool dupMessageShown = false;

            while (true)
            {
                try
                {
                    // With no peer there is no height to compare, but the stall watchdog still runs. This used to wait here
                    // for a peer, so a node that lost its last one stopped every check below and went silent.
                    if (!Globals.Nodes.Any())
                    {
                        await ChainProgressWatchdog.NoPeersTickAsync(ChainProgressWatchdog.NoP2PPeers, "Program.BlockHeightCheck", "P2P");
                        await Task.Delay(1000);
                        continue;
                    }
                    ChainProgressWatchdog.PeersSeen(ChainProgressWatchdog.NoP2PPeers);

                    await P2PClient.UpdateNodeHeights();

                    var maxHeight = Globals.Nodes.Values.Select(x => x.NodeHeight).OrderByDescending(x => x).FirstOrDefault();
                    if (maxHeight > Globals.LastBlock.Height)
                    {
                        P2PClient.UpdateMaxHeight(maxHeight);
                        _ = BlockDownloadService.GetAllBlocks();
                    }
                    else
                        P2PClient.UpdateMaxHeight(maxHeight);

                    // Wave 5: HASH-BASED fork detection (replaces the disabled time-based loop
                    // that caused the missing-block-22802 false positives). Compares the hash at
                    // our COMMITTED tip height against a majority of peers across 2 consecutive
                    // probes — production delays can never trigger it. Losing branch → bounded
                    // reorg (≤10) via the shared recovery interlock; deeper → FORK-TOO-DEEP,
                    // operator playbook. Guards + single-flight live inside CheckAsync.
                    _ = ForkDetectionService.CheckAsync("Program.BlockHeightCheck");

                    // WATCHDOG (Sep 2026): height-delta stall alarm on every role — the one signal
                    // a silently-failing consensus round cannot reset.
                    _ = ChainProgressWatchdog.TickAsync("Program.BlockHeightCheck");

                    // Lag is measured against a height at least two peers report, not the highest one peer claims.
                    var behindBelow = P2PClient.BehindBelow(Globals.Nodes.Values.Select(x => x.NodeHeight));
                    foreach (var node in Globals.Nodes.Values)
                    {
                        if (node.NodeHeight < behindBelow)
                        {
                            // CHURN-FIX: remember the eviction so ConnectToPeers does not re-dial this
                            // same lagging node 10 seconds later (a -1 height means the probe failed,
                            // which gets a shorter cooldown than confirmed lag).
                            PeerConnectionBackoff.MarkLagEvicted(node.NodeIP, probeFailed: node.NodeHeight < 0);
                            await P2PClient.RemoveNode(node);
                        }
                    }

                    DebugUtility.WriteToDebugFile("debug.txt", await StaticVariableUtility.GetStaticVars());
                    if (Globals.DuplicateAdjAddr)
                    {
                        if (!dupMessageShown)
                            StartupService.MainMenu();
                        dupMessageShown = true;
                    }

                    if (Globals.DuplicateAdjIP)
                    {
                        if (!dupMessageShown)
                            StartupService.MainMenu();
                        dupMessageShown = true;
                    }

                    if (!Globals.DuplicateAdjIP && !Globals.DuplicateAdjAddr)
                        dupMessageShown = false;

                    var Now = TimeUtil.GetTime();
                    foreach (var sig in Globals.Signatures.Where(x => Now - x.Value > 300))
                        Globals.Signatures.TryRemove(sig.Key, out _);
                }
                catch { }

                if (Globals.AdjudicateAccount != null)
                    await Task.Delay(1000);
                else
                    await Task.Delay(10000);
            }
        }

        #endregion

        #region Connection History Timer
        private static void connectionHistoryTimer_Elapsed(object sender) => VerifiedXCore.Utilities.SafeTask.Forget(connectionHistoryTimer_ElapsedAsync(sender), "Program.connectionHistoryTimer_Elapsed");

        private static async Task connectionHistoryTimer_ElapsedAsync(object sender)
        {
            try
            {
                if (Globals.AdjudicateAccount != null)
                {
                    var connectionQueueList = Globals.ConnectionHistoryDict.Values.ToList();

                    foreach (var cq in connectionQueueList)
                    {
                        new ConnectionHistory().Process(cq.IPAddress, cq.Address, cq.ConnectionTime, cq.WasSuccess);
                        Globals.ConnectionHistoryDict.TryRemove(cq.IPAddress, out _);
                    }

                    var conList = await ConnectionHistory.Read();

                    ConnectionHistory.WriteToConHistFile(conList);
                }
            }
            catch { }

        }

        #endregion

        #region Validator Registry Cleanup Timer (HAL-11 Fix)
        private static void validatorRegistryCleanupTimer_Elapsed(object sender) => VerifiedXCore.Utilities.SafeTask.Forget(validatorRegistryCleanupTimer_ElapsedAsync(sender), "Program.validatorRegistryCleanupTimer_Elapsed");

        private static async Task validatorRegistryCleanupTimer_ElapsedAsync(object sender)
        {
            try
            {
                if (Globals.StopAllTimers == false)
                {
                    // HAL-11 Fix: Cleanup stale pending validators
                    NetworkValidator.CleanupStaleValidators();
                    
                    // Log registry status for monitoring
                    var trustedValidators = Globals.NetworkValidators.Count;
                    var pendingValidators = NetworkValidator.GetPendingValidators().Count;
                    
                    LogUtility.Log($"Validator Registry Status - Trusted: {trustedValidators}, Pending: {pendingValidators}", "ValidatorRegistryCleanup");
                    
                    // Optional: Alert if too many pending validators (potential attack)
                    if (pendingValidators > 50)
                    {
                        ErrorLogUtility.LogError($"High number of pending validators detected: {pendingValidators}. Possible validator injection attack.", "ValidatorRegistryCleanup");
                    }
                }
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Error during validator registry cleanup: {ex.Message}", "ValidatorRegistryCleanup");
            }
        }

        #endregion

        #region Self Signed Cert
        private static X509Certificate2 GetSelfSignedCertificate()
        {
            var password = Guid.NewGuid().ToString();
            var commonName = "RBXSelfSignedCertAPI";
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
                if(RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                    certificate.FriendlyName = commonName;

                // Return the PFX exported version that contains the key
                return new X509Certificate2(certificate.Export(X509ContentType.Pfx, password), password, X509KeyStorageFlags.MachineKeySet);
            }
        }

        #endregion
    }
}
