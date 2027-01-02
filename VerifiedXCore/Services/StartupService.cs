using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Sockets;
using System.Numerics;
using System.Text;
using System.Threading.Tasks;
using VerifiedXCore.Extensions;
using Newtonsoft.Json;
using VerifiedXCore.Beacon;
using VerifiedXCore.Data;
using VerifiedXCore.EllipticCurve;
using VerifiedXCore.Models;
using VerifiedXCore.P2P;
using VerifiedXCore.Utilities;
using Spectre.Console;
using System.Collections.Concurrent;
using System.Security.Cryptography.Xml;
using Microsoft.AspNetCore.SignalR.Client;
using VerifiedXCore.Nodes;
using System.Net;
using System.Security;
using System.Xml.Linq;
using System.Data;
using System.Diagnostics;
using VerifiedXCore.DST;
using VerifiedXCore.Models.DST;
using VerifiedXCore.Arbiter;
using VerifiedXCore.Models.SmartContracts;
using VerifiedXCore.Bitcoin.Models;
using Newtonsoft.Json.Linq;

namespace VerifiedXCore.Services
{
    internal class StartupService
    {

        internal static void AnotherInstanceCheck()
        {
            using (TcpClient tcpClient = new TcpClient())
            {
                try
                {
                    var port = Globals.Port;
                    tcpClient.Connect("127.0.0.1", port);
                    LogUtility.Log($"CLI Already Running on port {port}. Closing new instance.", "StartupService.AnotherInstanceCheck()");
                    Environment.Exit(0);
                }
                catch (Exception)
                {
                    ConsoleWriterService.Output("Application Starting...");
                }
            }
        }

        internal static void PopulateTokenDictionary()
        {
            var accounts = AccountData.GetAccounts().Query().Where(x => true).ToList();
            var rAccounts = ReserveAccount.GetReserveAccounts();

            if(accounts?.Count > 0)
            {
                foreach(var account in accounts) 
                {
                    var stateAccount = StateData.GetSpecificAccountStateTrei(account.Address);
                    if(stateAccount != null)
                    {
                        if(stateAccount.TokenAccounts?.Count > 0)
                        {
                            var tokenAccountList = stateAccount.TokenAccounts;
                            foreach(var tokenAccount in tokenAccountList)
                            {
                                var tokenContract = SmartContractStateTrei.GetSmartContractState(tokenAccount.SmartContractUID);
                                if(tokenContract != null)
                                {
                                    var tokenDetails = tokenContract.TokenDetails;
                                    if(tokenDetails != null)
                                    {
                                        Globals.Tokens.TryAdd(tokenAccount.SmartContractUID, tokenDetails);
                                    }
                                }
                            }
                        }
                    }
                }
            }

            if (rAccounts?.Count > 0)
            {
                foreach (var rAccount in rAccounts)
                {
                    var stateAccount = StateData.GetSpecificAccountStateTrei(rAccount.Address);
                    if (stateAccount != null)
                    {
                        if (stateAccount.TokenAccounts?.Count > 0)
                        {
                            var tokenAccountList = stateAccount.TokenAccounts;
                            foreach (var tokenAccount in tokenAccountList)
                            {
                                var tokenContract = SmartContractStateTrei.GetSmartContractState(tokenAccount.SmartContractUID);
                                if (tokenContract != null)
                                {
                                    var tokenDetails = tokenContract.TokenDetails;
                                    if (tokenDetails != null)
                                    {
                                        Globals.Tokens.TryAdd(tokenAccount.SmartContractUID, tokenDetails);
                                    }
                                }
                            }
                        }
                    }
                }
            }
        }

        internal static void ClearValidatorDups()
        {
            ValidatorService.ClearDuplicates();
        }

        internal static void ClearOldValidatorDups()
        {
            ValidatorService.ClearOldValidator();
        }
        /// <summary>The block store's tip as the databases open (-1: none, or unreadable).</summary>
        private static long TipAtOpen()
        {
            try { return BlockchainData.GetHeight(); }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"The tip could not be read as the databases opened ({ex.Message}); the restart floor counts from the synced tip only.", "StartupService.TipAtOpen");
                return -1;
            }
        }

        internal static void StartupDatabase()
        {
            ConsoleWriterService.Output("Initializing VerifiedX Database...");
            DbContext.Initialize();
            // One writer for what this node signs, and a node whose record is missing signs nothing slashable for a while.
            // Every start sets the restart floor pending, with the tip the block store opened at as part of its count tip.
            SigningRecord.OnStart(DbContext.ConfigExistedAtOpen, GetPathUtility.GetDatabasePath(), TipAtOpen());
            // A stop left by a restore that failed after wiping the state holds from the first moment the node can take
            // a block, not only once the startup restore attempt runs.
            SnapshotRestoreUtility.RecallStateDestroyed();
            // NEW-01: remove private keys that older builds wrote to the wallet database in plaintext.
            KeyPersistenceScrub.Run(DbContext.DB_Wallet, GetPathUtility.GetDatabasePath() + DbContext.RSRV_DB_WALLET_NAME);
            var peerDb = Peers.GetAll();
            Globals.BannedIPs = new ConcurrentDictionary<string, Peers>(
                peerDb.Find(x => x.IsBanned || x.IsPermaBanned).ToArray().ToDictionary(x => x.PeerIP, x => x));

            // VALIDATOR-REJOIN-FIX: Reset stale FailCounts for validator peers on startup.
            // When validators go offline for extended periods, the remaining nodes accumulate
            // FailCounts in the thousands for those IPs. With FailCount > 600, IsOutgoing is
            // set to false and persisted. This prevents P2P connections from being established
            // to/from those validators after restart, even though the nodes are back online.
            // Resetting at startup ensures returning validators can re-establish P2P connections.
            ResetStaleValidatorPeerFailCounts();
        }

        /// <summary>
        /// VALIDATOR-REJOIN-FIX: Reset FailCount and IsOutgoing for validator peers at startup.
        /// High FailCounts from prolonged offline periods prevent P2P connection establishment.
        /// The blockchain is the source of truth — a validator's on-chain presence (REGISTER/HEARTBEAT TX)
        /// proves legitimacy, not the P2P connection history. Resetting these counters allows
        /// returning validators to re-establish connections and rejoin the network.
        /// </summary>
        internal static void ResetStaleValidatorPeerFailCounts()
        {
            try
            {
                var peerDb = Peers.GetAll();
                if (peerDb == null) return;

                var staleValidatorPeers = peerDb.Find(x => x.IsValidator && (x.FailCount > 10 || !x.IsOutgoing)).ToList();
                if (!staleValidatorPeers.Any()) return;

                int resetCount = 0;
                foreach (var peer in staleValidatorPeers)
                {
                    var oldFailCount = peer.FailCount;
                    var oldIsOutgoing = peer.IsOutgoing;
                    peer.FailCount = 0;
                    peer.IsOutgoing = true;
                    peerDb.UpdateSafe(peer);
                    resetCount++;
                    LogUtility.Log(
                        $"VALIDATOR-REJOIN-FIX: Reset stale peer {peer.PeerIP} (addr={peer.ValidatorAddress}): " +
                        $"FailCount {oldFailCount}→0, IsOutgoing {oldIsOutgoing}→true",
                        "StartupService.ResetStaleValidatorPeerFailCounts()");
                }

                if (resetCount > 0)
                {
                    ConsoleWriterService.Output($"[Startup] Reset {resetCount} stale validator peer FailCounts to allow P2P reconnection.");
                    LogUtility.Log(
                        $"VALIDATOR-REJOIN-FIX: Reset {resetCount} stale validator peer FailCounts on startup.",
                        "StartupService.ResetStaleValidatorPeerFailCounts()");
                }
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Error resetting stale validator peer fail counts: {ex.Message}",
                    "StartupService.ResetStaleValidatorPeerFailCounts()");
            }
        }

        /// <summary>
        /// VALIDATOR-REJOIN-FIX: Scan the last N blocks for VBTC_V2_VALIDATOR_HEARTBEAT and
        /// VBTC_V2_VALIDATOR_REGISTER transactions. For each one found, hydrate Globals.NetworkValidators
        /// with the validator's address and IP from the on-chain TX data.
        /// 
        /// This is the blockchain-as-source-of-truth approach: a TX in a committed block is the
        /// strongest proof of validator liveness. No DB trust, no P2P dependency — just the chain.
        /// 
        /// Called after chain sync completes but BEFORE the liveness sweep, so returning validators
        /// that broadcast heartbeat TXs during the caster's downtime are discovered and present
        /// when the sweep checks them.
        /// </summary>
        internal static void ScanRecentBlocksForValidators()
        {
            const int SCAN_DEPTH = 500; // Scan last 500 blocks for validator TXs

            try
            {
                var lastHeight = Globals.LastBlock.Height;
                if (lastHeight <= 0) return;

                var startHeight = Math.Max(0, lastHeight - SCAN_DEPTH);
                var blockChain = BlockchainData.GetBlocks();
                int hydratedCount = 0;
                var currentTime = TimeUtil.GetTime();

                LogUtility.Log(
                    $"VALIDATOR-REJOIN-SCAN: Starting scan of blocks {startHeight}→{lastHeight} for HEARTBEAT/REGISTER TXs",
                    "StartupService.ScanRecentBlocksForValidators");

                for (long h = startHeight; h <= lastHeight; h++)
                {
                    try
                    {
                        var block = blockChain.Query().Where(x => x.Height == h).FirstOrDefault();
                        if (block == null || block.Transactions == null || block.Transactions.Count <= 1)
                            continue;

                        foreach (var tx in block.Transactions)
                        {
                            if (tx.TransactionType != TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT &&
                                tx.TransactionType != TransactionType.VBTC_V2_VALIDATOR_REGISTER)
                                continue;

                            try
                            {
                                if (string.IsNullOrEmpty(tx.Data)) continue;

                                var txData = JObject.Parse(tx.Data);
                                var validatorAddress = txData["ValidatorAddress"]?.ToString();
                                var ipAddress = txData["IPAddress"]?.ToString();

                                if (string.IsNullOrEmpty(validatorAddress) || string.IsNullOrEmpty(ipAddress))
                                    continue;

                                // Validate IP format
                                var cleanIP = ipAddress.Replace("::ffff:", "");
                                if (!System.Net.IPAddress.TryParse(cleanIP, out _))
                                    continue;

                                // Skip if already in NetworkValidators with a recent LastSeen
                                if (Globals.NetworkValidators.TryGetValue(validatorAddress, out var existing))
                                {
                                    // Update LastSeen and IP if the block is newer
                                    if (block.Timestamp > existing.LastSeen)
                                    {
                                        existing.LastSeen = block.Timestamp;
                                        existing.IPAddress = cleanIP;
                                        existing.CheckFailCount = 0;
                                        Globals.NetworkValidators[validatorAddress] = existing;
                                    }
                                    continue;
                                }

                                // Add new entry — the TX on-chain IS the proof of legitimacy
                                var netVal = new NetworkValidator
                                {
                                    Address = validatorAddress,
                                    IPAddress = cleanIP,
                                    PublicKey = txData["FrostPublicKey"]?.ToString() ?? "",
                                    IsFullyTrusted = false,
                                    LastSeen = block.Timestamp,
                                    FirstSeenAtHeight = block.Height,
                                    CheckFailCount = 0,
                                    FirstAdvertised = block.Timestamp,
                                };

                                if (Globals.NetworkValidators.TryAdd(validatorAddress, netVal))
                                {
                                    hydratedCount++;
                                }
                            }
                            catch { /* skip malformed TX data */ }
                        }
                    }
                    catch { /* skip unreadable block */ }
                }

                // Clear proof cache so the new validators are included in proof generation
                if (hydratedCount > 0)
                {
                    Utilities.ProofUtility.ClearProofGenerationCache();
                }

                LogUtility.Log(
                    $"VALIDATOR-REJOIN-SCAN: Complete. Scanned {lastHeight - startHeight} blocks, hydrated {hydratedCount} validators. " +
                    $"NetworkValidators.Count now = {Globals.NetworkValidators.Count}",
                    "StartupService.ScanRecentBlocksForValidators");
                ConsoleWriterService.Output(
                    $"[Startup] Blockchain validator scan: found {hydratedCount} validators in last {SCAN_DEPTH} blocks.");
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"VALIDATOR-REJOIN-SCAN error: {ex.Message}",
                    "StartupService.ScanRecentBlocksForValidators");
            }
        }

        public static void EncryptedPasswordEntry() => VerifiedXCore.Utilities.SafeTask.Forget(EncryptedPasswordEntryAsync(), "StartupService.EncryptedPasswordEntry");

        private static async Task EncryptedPasswordEntryAsync()
        {
            bool exit = false;
            while (!exit)
            {
                var password = "";
                if(Globals.EncryptPassword.Length > 0)
                {
                    Console.WriteLine("Password loaded from args...");
                    password = Globals.EncryptPassword.ToUnsecureString();
                }
                else
                {
                    Console.WriteLine("Please enter validator password.");
                    password = Console.ReadLine();
                }
                
                if (!string.IsNullOrEmpty(password))
                {
                    Globals.EncryptPassword = password.ToSecureString();
                    var account = AccountData.GetSingleAccount(Globals.ValidatorAddress);
                    BigInteger b1 = BigInteger.Parse(account.GetKey, NumberStyles.AllowHexSpecifier);//converts hex private key into big int.
                    PrivateKey privateKey = new PrivateKey("secp256k1", b1);

                    var randString = RandomStringUtility.GetRandomString(8);

                    var signature = SignatureService.CreateSignature(randString, privateKey, account.PublicKey);
                    // The signature alone proves nothing when the account's key is still stored in plaintext.
                    var sigVerify = SignatureService.VerifySignature(account.Address, randString, signature)
                        && !WalletEncryptionService.RefusesUnlock(password);

                    if(sigVerify)
                    {
                        password = "";
                        exit = true;
                        VerifiedXCore.Bitcoin.FROST.Models.FrostValidatorKeyStore.SealPlaintextSharesIfUnlocked(); // FROST key shares follow the wallet too
                    }
                    else
                    {
                        password = "";
                        Globals.EncryptPassword.Dispose();
                        Globals.EncryptPassword = new SecureString();
                        Console.WriteLine("Password was incorrect. Please attempt again");
                        Console.WriteLine("If you would like to turn off validating to proceed please type 'y' and press enter. To try again type 'n'.");
                        var response = Console.ReadLine();
                        if(!string.IsNullOrEmpty(response))
                        {
                            if(response.ToLower() == "y")
                            {
                                await ValidatorService.DoMasterNodeStop();
                                exit = true;
                            }
                        }
                        
                    }
                }
            }
        }

        public static void EncryptedPasswordEntryAdj() => VerifiedXCore.Utilities.SafeTask.Forget(EncryptedPasswordEntryAdjAsync(), "StartupService.EncryptedPasswordEntryAdj");

        private static async Task EncryptedPasswordEntryAdjAsync()
        {
            bool exit = false;
            while (!exit)
            {
                var password = "";
                if (Globals.EncryptPassword.Length > 0)
                {
                    Console.WriteLine("Password loaded from args...");
                    password = Globals.EncryptPassword.ToUnsecureString();
                }
                else
                {
                    Console.WriteLine("Please enter validator password.");
                    password = Console.ReadLine();
                }
                if (!string.IsNullOrEmpty(password))
                {
                    Globals.EncryptPassword = password.ToSecureString();
                    var account = Globals.AdjudicateAccount;
                    BigInteger b1 = BigInteger.Parse(account.GetKey, NumberStyles.AllowHexSpecifier);//converts hex private key into big int.
                    PrivateKey privateKey = new PrivateKey("secp256k1", b1);

                    var randString = RandomStringUtility.GetRandomString(8);

                    var signature = SignatureService.CreateSignature(randString, privateKey, account.PublicKey);
                    // The signature alone proves nothing when the account's key is still stored in plaintext.
                    var sigVerify = SignatureService.VerifySignature(account.Address, randString, signature)
                        && !WalletEncryptionService.RefusesUnlock(password);

                    if (sigVerify)
                    {
                        Globals.AdjudicatePrivateKey = privateKey;
                        password = "";
                        exit = true;
                        VerifiedXCore.Bitcoin.FROST.Models.FrostValidatorKeyStore.SealPlaintextSharesIfUnlocked(); // FROST key shares follow the wallet too
                    }
                    else
                    {
                        password = "";
                        Globals.EncryptPassword.Dispose();
                        Globals.EncryptPassword = new SecureString();
                        Console.WriteLine("Password was incorrect. Please attempt again");
                    }
                }
            }
        }

        internal static void SetAdjudicatorAddresses()
        {
            Globals.LastBlock = BlockchainData.GetLastBlock() ?? new Block { Height = -1 };

            // The attestation and bond tables belong to the heights this release starts them at (see the two methods).
            try
            {
                VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.ClearIfBeforeItsStart(Globals.LastBlock.Height);
                var otherSettings = VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.BuiltUnderOtherSettings(Globals.LastBlock.Height);
                if (otherSettings != null)
                {
                    ErrorLogUtility.LogError($"State must be rebuilt from the chain: {otherSettings}.", "StartupService.SetAdjudicatorAddresses()");
                    StateTreiStatusService.SetFailed($"Attestation state built under other settings: {otherSettings}.");
                }
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Checking the attestation tables at start failed: {ex.Message}", "StartupService.SetAdjudicatorAddresses()");
            }

            var signerDB = Signer.GetSigners();
            var Signers = signerDB.FindAll().ToArray();

            Globals.RetiredSigners = new ConcurrentDictionary<string, bool>
            {
                ["RBxy1XGZ72f6YqktseaLJ1sJsE9u5DF3sp"] = true,
                ["RBxkrs6snuTuHjAfzedXGzRixfeyvQfy7m"] = true,
                ["RBxz1j5veSPrBg4RSyYD4CZ9BY6LPQ65gM"] = true,
                ["RBx1FNEvjB97HRdreDg3zHCNCSSEvSyBTE"] = true,
            };

            if (Signers.Any())
            {
                Signer.Signers = new ConcurrentDictionary<(string Address, long StartHeight), long?>(
                    Signers.ToDictionary(x => (x.Address, x.StartHeight), x => x.EndHeight));
            }
            else
            {
                Signer.Signers = Globals.IsTestNet ? new ConcurrentDictionary<(string, long), long?>
                {
                    [("xBRxhFC2C4qE21ai3cQuBrkyjXnvP1HqZ8", 0)] = null,
                    [("xBRA57xaL612t35aac1WWQxYQ2ipTV5WcF", 0)] = null,
                    [("xBREKz8TcSh7uhs5mNrWttGkrciaq2jy3V", 0)] = null,
                    [("xBRHXgEwJEqZad6USusAXJfz7Pc6KHViix", 0)] = null,
                    [("xBRgsdHnRBnpbBNTfWPk2dKdNbfKs9GDWK", 0)] = null,
                } :
                new ConcurrentDictionary<(string, long), long?>
                {
                    //[("RBxy1XGZ72f6YqktseaLJ1sJsE9u5DF3sp", Globals.V3Height)] = null,
                    //[("RBxkrs6snuTuHjAfzedXGzRixfeyvQfy7m", Globals.V3Height)] = null,
                    //[("RBxz1j5veSPrBg4RSyYD4CZ9BY6LPQ65gM", Globals.V3Height)] = null,
                    //[("RBx1FNEvjB97HRdreDg3zHCNCSSEvSyBTE", Globals.V3Height)] = null,
                    [("RBxuRe1PorrpUCSbcmBk4JDHCxeADAkXyX", Globals.V3Height)] = null,
                    [("RBxfsqZ28nZt9wM9rNeacfxqPFUkKfXWM7", Globals.V3Height)] = null,
                    [("RBxc2kz67W2zvb3yGxzACEQqgFiiBfYSTY", Globals.V3Height)] = null,
                };

                foreach (var signer in Signer.Signers.Select(x => new Signer { Address = x.Key.Address, StartHeight = x.Key.StartHeight, EndHeight = x.Value }))
                    signerDB.InsertSafe(signer);
            }

            var Accounts = AccountData.GetAccounts().FindAll().ToArray();
            Globals.AdjudicateAccount = Accounts.Where(x => Globals.Signers.ContainsKey(x.Address)).FirstOrDefault();
            if (Globals.AdjudicateAccount != null)
            {
                BigInteger b1 = BigInteger.Parse(Globals.AdjudicateAccount.GetKey, NumberStyles.AllowHexSpecifier);//converts hex private key into big int.
                Globals.AdjudicatePrivateKey = new PrivateKey("secp256k1", b1);
            }            
        }

        internal static void HDWalletCheck()
        {
            var check = HDWallet.HDWalletData.GetHDWallet();
            if(check != null)
            {
                Globals.HDWallet = true;
            }
        }

        internal static void EncryptedWalletCheck()
        {
            var keystore = Keystore.GetKeystore();
            if (keystore != null)
            {
                if(keystore.FindAll().Count() > 0)
                    Globals.IsWalletEncrypted = true;
            }

            // A password given with encpass= is set before the database opens, unchecked; the GUI and plain wallet
            // starts never reach the checked prompts. Not this wallet's password: the wallet stays locked.
            if (Globals.EncryptPassword.Length > 0 && WalletEncryptionService.RefusesUnlock(Globals.EncryptPassword.ToUnsecureString()))
            {
                Globals.EncryptPassword = new System.Security.SecureString();
                ErrorLogUtility.LogError("The encpass start argument is not this wallet's password; the wallet stays locked.", "StartupService.EncryptedWalletCheck()");
                Console.WriteLine("The encpass password is not this wallet's password; the wallet stays locked.");
            }
        }
        internal static string NetworkChainRef => Globals.IsTestNet
            ? "t_testnet1"
            : "m1_Gi9RNxviAq1TmvuPZsZBzdAa8AWVJtNa7cm1dFaT4dWDbdqSNSTh";

        internal static void SetBlockchainChainRef()
        {
            BlockchainData.ChainRef = NetworkChainRef;
            LogUtility.Log("VFX ChainRef - " + BlockchainData.ChainRef, "StartupService.SetBlockchainChainRef()");
        }

        internal static void CheckBlockRefVerToDb()
        {
            if (GenesisRules.Selected) return; // Already checked at open. Never migrate a selected chain automatically.
            var genesisBlock = BlockchainData.GetGenesisBlock();
            if(genesisBlock != null)
            {
                if(genesisBlock.ChainRefId != BlockchainData.ChainRef)
                {
                    //migrate to new chain ref.
                    DbContext.MigrateDbNewChainRef();
                }
            }
        }

        /// <summary>
        /// How the last run ended, and the record of this one. <paramref name="skipStateSync"/>: the "skip" argument, which leaves out the wait
        /// after an improper stop only. The state such a stop may have left is flagged with it too.
        /// </summary>
        internal static async Task RunSettingChecks(bool skipStateSync = false)
        {
            Settings? settings = null;
            try { settings = Settings.GetSettings(); }
            catch (Exception ex) { ErrorLogUtility.LogError($"The settings could not be read: {ex.Message}", "StartupService.RunSettingChecks"); }
            if (settings != null)
            {
                if (!settings.CorrectShutdown)
                {
                    // ROOT-CAUSE FIX: An improper shutdown (crash / process kill — e.g. a non-graceful
                    // wallet update) can interrupt a block commit between AddBlock (chain DB) and
                    // UpdateTreis (AccountStateTrei DB). Those are separate, non-atomic LiteDB files, so
                    // the block survives while its state mutations are lost — a permanent
                    // "new account with no balance" hole that gets the node stuck on a later block.
                    // The StateTreiStatus flag is only written by a full rebuild, so it stays stale-green
                    // and can't detect this. Force an integrity rebuild: mark the state trie not-synced
                    // so DownloadBlocksOnStart runs ResetTreis before syncing blocks.
                    if (!Debugger.IsAttached && Globals.LastBlock.Height > 0)
                    {
                        ErrorLogUtility.LogError(
                            "[STARTUP] Improper shutdown detected — state trie may be inconsistent with the chain. " +
                            "Flagging for full state rebuild (ResetTreis) before block sync.",
                            "StartupService.RunSettingChecks");
                        StateTreiStatusService.SetFailed("Improper shutdown — state trie integrity not guaranteed.");
                    }
                }

                
                var now = DateTime.Now;
                var lastShutDown = settings.LastShutdown;

                if (lastShutDown != null && settings.CorrectShutdown && Globals.LastBlock.Height > 0)
                {
                    if (!Debugger.IsAttached && lastShutDown.Value.AddSeconds(20) > now)
                    {
                        var diff = Convert.ToInt32((lastShutDown.Value.AddSeconds(20) - now).TotalMilliseconds);
                        Console.WriteLine("Wallet was restarted too fast. Startup will continue in a moment. Do not close wallet.");
                        await Task.Delay(diff);//make the wallet wait if restart is too fast
                    }
                }
                else
                {
                    if (!Debugger.IsAttached && Globals.LastBlock.Height > 0 && !skipStateSync)
                    {
                        Console.WriteLine("Wallet was restarted too fast or improperly closed. Startup will continue in a moment. Do not close wallet.");
                        await Task.Delay(15000);
                    }
                }
                

            }

            // While the file may still say that the last run ended cleanly, a crash of this one would go unseen at the next start.
            if (settings == null || !await Settings.RecordStartAsync())
            {
                // Stopped while it starts: that exit is under way, and nothing is wrong with the disk.
                if (DbBackgroundWork.CloseRequested) { await NodeShutdown.ExitAsync(0, "stopped while starting"); return; }
                const string message = "The start of this run could not be written to the settings database, so the node does not start. Check that the disk is not full and that the database folder can be written to, then start it again.";
                ErrorLogUtility.LogError(message, "StartupService.RunSettingChecks");
                Console.WriteLine(message);
                await NodeShutdown.ExitAsync(NodeShutdown.StayDownCode, "the start could not be recorded");
            }
        }

        internal static void SetBlockHeight()
        {
            Globals.LastBlock.Height = BlockchainData.GetHeight();
            LogUtility.Log("VFX Height - " + Globals.LastBlock.Height.ToString(), "Main");
        }

        internal static void SetLastBlock()
        {
            // When this node took the blocks it holds is known only for the chain this process follows.
            VreeElection.ForgetArrivalsFrom(0);
            if(Globals.LastBlock.Height != -1)
            {
                Globals.LastBlock = BlockchainData.GetLastBlock();
            }
            // The state on disk was applied through the stored tip when the node stopped (a rebuild or restore that did not
            // finish says otherwise, and keeps the node from judging blocks): what the slashing digest is read against.
            StateData.SeedStateAppliedThroughAtStart();
        }

        /// <summary>
        /// Finishes the stored tip when the last run ended before its state was in (<see cref="BlockApplyRecord"/>), before anything is
        /// read from that state, judged on it or stored above it: a block no write of which was made is applied, and the payments due
        /// at it are settled, as when it was taken. A block cut off between its writes cannot be finished; the state is flagged for a
        /// restore or a rebuild. A state already flagged, or being replaced, is left to that.
        /// </summary>
        internal static async Task FinishLastBlockAsync()
        {
            await BlockValidatorService.ValidateBlockSemaphore.WaitAsync();
            try { await FinishLastBlockInTheLockAsync(); }
            finally { BlockValidatorService.ValidateBlockSemaphore.Release(); }
        }

        /// <summary>
        /// The stored tip is still to be finished, or it is not known whether it is: what says so could not be read. Asked again at the
        /// start's check and before a block is judged, and none is judged until it is known: a block applied over it would leave it so for good.
        /// </summary>
        internal static bool LastBlockIsOpen { get; private set; }

        /// <summary>As <see cref="FinishLastBlockAsync"/>, for a caller that holds ValidateBlockSemaphore. False while it is left open.</summary>
        internal static async Task<bool> FinishLastBlockInTheLockAsync()
        {
            var tip = Globals.LastBlock;
            var asked = LastBlockIsOpen;
            LastBlockIsOpen = false;
            if (tip == null || tip.Height < 0 || SnapshotRestoreUtility.StateDestroyedByFailedRestore) return true;
            BlockApplyRecord.Tip came;
            try { came = BlockApplyRecord.Of(tip); }
            catch (Exception ex)
            {
                if (!asked) ErrorLogUtility.LogError($"How far block {tip.Height} came before this node stopped could not be read. No block is taken until it is: {ex.Message}", "StartupService.FinishLastBlockAsync");
                return !(LastBlockIsOpen = true);
            }
            if (StateTreiStatusService.CannotBeRead())
            {
                if (came is BlockApplyRecord.Tip.NotApplied or BlockApplyRecord.Tip.NotSettled) return !(LastBlockIsOpen = true);
                if (came != BlockApplyRecord.Tip.CutOff) return true; // nothing to finish
            }
            else
            {
                StateData.SeedStateAppliedThroughAtStart(); // left open when this was
                if (StateTreiStatusService.IsBeingReplaced() || StateTreiStatusService.HoldsStateAppliedThroughDown()) return true;
            }
            try
            {
                switch (came)
                {
                    case BlockApplyRecord.Tip.Unknown:
                        BlockApplyRecord.DoneThrough(tip.Height); // taken as applied, as before there was a record
                        break;
                    case BlockApplyRecord.Tip.NotApplied:
                        ConsoleWriterService.Output($"[STARTUP] Block {tip.Height} was stored and not applied when this node stopped: applying it now.");
                        await BlockValidatorService.ApplyAndSettleAsync(tip);
                        break;
                    case BlockApplyRecord.Tip.NotSettled:
                        await ReserveService.Run();
                        BlockApplyRecord.Done(tip);
                        break;
                    case BlockApplyRecord.Tip.CutOff:
                        ConsoleWriterService.Output($"[STARTUP] ERROR: This node stopped while it was applying a block to its state (tip {tip.Height}). Some of its writes may be missing.");
                        StateTreiStatusService.SetIncompleteApply($"The node stopped while it was applying a block to its state (tip {tip.Height}).");
                        break;
                }
            }
            catch (Exception ex)
            {
                StateTreiStatusService.SetIncompleteApply($"Block {tip.Height}, not finished when this node stopped, could not be finished at its start: {ex.Message}");
            }
            return true;
        }

        internal static void SetLastBlockchainPoint() => VerifiedXCore.Utilities.SafeTask.Forget(SetLastBlockchainPointAsync(), "StartupService.SetLastBlockchainPoint");

        private static async Task SetLastBlockchainPointAsync()
        {
            if(Globals.LastBlock.Height != -1)
            {
                var header = Blockchain.GetLastBlockchainPoint();
                if(header != null)
                {
                    Globals.Blockchain = header;
                    if(header.Height < Globals.LastBlock.Height)
                    {
                        await Blockchain.PerformHeaderCreation(header.Height);
                    }
                }
                else
                {
                    await Blockchain.PerformHeaderCreation(); //this only happens once.
                }
            }
        }
        internal static void RunStateSync() => VerifiedXCore.Utilities.SafeTask.Forget(RunStateSyncAsync(), "StartupService.RunStateSync");

        private static async Task RunStateSyncAsync()
        {            
            if (Globals.AdjudicateAccount == null)
                await StateTreiSyncService.SyncAccountStateTrei();
        }
        internal static void RunRules()
        {
            //no rules needed at this time
        }

        internal static async Task StartBeacon()
        {
            try
            {
                if(Globals.SelfBeacon?.SelfBeaconActive == true)
                {
                    _ = BeaconServerFast.StartBeaconServer();
                    // NEW-03 (follow-up): the legacy TCP beacon (BeaconServer on BeaconPort, 23338/33338) is no longer
                    // started. No client uses it (uploads/downloads go through the HTTP beacon: Send_New/Receive_New),
                    // and it read a caller-chosen length (up to ~2 GB) into a new buffer per connection before any
                    // authorization, on unbounded threads - any caller could exhaust the node's memory.
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine(ex.ToString());
            }
        }

        public static async Task GetArbiters()
        {
            if(Globals.IsTestNet)
            {
                Globals.Arbiters = new List<Models.Arbiter>
                {
                    new Models.Arbiter {
                        Address = "xMpa8DxDLdC9SQPcAFBc2vqwyPsoFtrWyC",
                        SigningAddress = "xPqVbS8X6X9ofeD5F2VsEV4KHBeMZoVawa",
                        Generation = 0,
                        IPAddress = "40.160.225.225",
                        StartOfService = 1715745443,
                        Title = "Arbiter1"
                    },
                    new Models.Arbiter {
                        Address = "xBRzJUZiXjE3hkrpzGYMSpYCHU1yPpu8cj",
                        SigningAddress = "",
                        Generation = 0,
                        IPAddress = "40.160.233.196",
                        StartOfService = 1715745443,
                        Title = "Arbiter2"
                    }
                };
            }
            else
            {
                //TODO: Call to SEED/Peers
                //TODO.2: Create initial seeding protocol.
                Globals.Arbiters = new List<Models.Arbiter>
                {
                    new Models.Arbiter {
                        Address = "RK28ywrBfEXV5EuARn3etyVXMtcmywNxnM",
                        SigningAddress = "",
                        Generation = 0,
                        IPAddress = "15.204.9.193",
                        StartOfService = 3074180,
                        Title = "Arbiter1"
                    },
                    new Models.Arbiter {
                        Address = "RFoKrASMr19mg8S71Lf1F2suzxahG5Yj4N",
                        SigningAddress = "",
                        Generation = 0,
                        IPAddress = "15.204.9.117",
                        StartOfService = 3074180,
                        Title = "Arbiter2"
                    }
                };

            }
        }

        public static void ArbiterCheck()
        {
            // NEW-28: V1 vBTC is retired, so arbiter mode (V1 deposit addresses and withdrawal signing) no longer starts.
            if (VerifiedXCore.Bitcoin.Services.TokenizationService.V1Retired)
            {
                Globals.IsArbiter = false;
                if (!string.IsNullOrEmpty(Globals.ValidatorAddress) && Globals.Arbiters.Any(x => x.Address == Globals.ValidatorAddress))
                    LogUtility.Log("Arbiter mode not started: legacy V1 vBTC is retired.", "StartupService.ArbiterCheck()");
                return;
            }

            if(!string.IsNullOrEmpty(Globals.ValidatorAddress))
            {
                if (Globals.Arbiters.Any(x => x.Address == Globals.ValidatorAddress))
                {
                    Globals.IsArbiter = true;
                    //TODO: Create Address
                    var account = AccountData.GetSingleAccount(Globals.ValidatorAddress);
                    if(account != null)
                    {
                        var signingAccount = AccountData.GenerateArbiterSigningAccount(account.GetKey);
                        Globals.ArbiterSigningAddress = signingAccount;
                    }
                    else
                    {
                        Globals.IsArbiter = false;
                    }
                }
            }
        }

        internal static async Task StartArbiter()
        {
            try
            {
                if (Globals.IsArbiter)
                {
                    _ = ArbiterServer.Start();
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine(ex.ToString());
            }
        }

        internal static async Task StartDSTServer()
        {
            try
            {
                Console.WriteLine("DST Service Started.");
                LogUtility.Log("DST Service Started.", "StartupService.StartDSTServer()");
                _ = DSTServer.Run();
            }
            catch (Exception ex)
            {
                Console.WriteLine(ex.ToString());
            }

        }

        internal static async Task SetSelfBeacon()
        {
            var beacons = Beacons.GetBeacons();
            if(beacons != null)
            {
                var selfBeacon = beacons.Query().Where(x => x.SelfBeacon).FirstOrDefault();
                if(selfBeacon != null)
                    Globals.SelfBeacon = selfBeacon;
            }
        }

        internal static void LoadBeacons()
        {
            var beacons = Beacons.GetBeacons();
            if(beacons != null)
            {
                BootstrapBeacons();
                var beaconList = beacons.Query().Where(x => true).ToEnumerable();
                if(beaconList.Count() == 0)
                {
                    //seed beacons
                    beaconList = beacons.Query().Where(x => true).ToEnumerable();
                    if(beaconList.Count() > 0)
                    {
                        foreach(var beacon in beaconList)
                        {
                            Globals.Beacons.TryAdd(beacon.IPAddress, beacon);
                        }
                    }
                    else
                    {
                        ErrorLogUtility.LogError("Failed to seed Beacons. NFT Transfers will not work.", "StartupService.LoadBeacons()");
                    }
                }
                else
                {
                    foreach (var beacon in beaconList)
                    {
                        Globals.Beacons.TryAdd(beacon.IPAddress, beacon);
                    }
                }
            }                

        }

        internal static void BootstrapBeacons()
        {
            var beacons = Beacons.GetBeacons();
            if(beacons != null )
            {
                if (!Globals.IsTestNet)
                {
                    //Delete old beacons from alpha.
                    //remove this code after new versions
                    List<Beacons> beaconList = new List<Beacons>
                    {
                        new Beacons { IPAddress = "162.248.14.123", Name = "Lily Beacon V2", Port = Globals.Port + 1 + 20000, BeaconUID = "LilyBeaconV2", DefaultBeacon = true, AutoDeleteAfterDownload = true, FileCachePeriodDays = 2, IsPrivateBeacon = false, SelfBeacon = false, SelfBeaconActive = false, BeaconLocator = "", Region = 1 },
                        new Beacons { IPAddress = "144.126.149.104",Name = "Wisteria Beacon V2", Port = Globals.Port + 1 + 20000, BeaconUID = "WisteriaBeaconV2", DefaultBeacon = true, AutoDeleteAfterDownload = true, FileCachePeriodDays = 2, IsPrivateBeacon = false, SelfBeacon = false, SelfBeaconActive = false, BeaconLocator = "", Region = 1 },
                        new Beacons { IPAddress = "144.126.150.118", Name = "Tulip Beacon V2", Port = Globals.Port + 1 + 20000, BeaconUID = "TulipBeaconV2", DefaultBeacon = true, AutoDeleteAfterDownload = true, FileCachePeriodDays = 2, IsPrivateBeacon = false, SelfBeacon = false, SelfBeaconActive = false, BeaconLocator = "", Region = 1 },
                        new Beacons { IPAddress = "89.117.21.39", Name = "Sunflower Beacon V2", Port = Globals.Port + 1 + 20000, BeaconUID = "SunflowerBeaconV2", DefaultBeacon = true, AutoDeleteAfterDownload = true, FileCachePeriodDays = 2, IsPrivateBeacon = false, SelfBeacon = false, SelfBeaconActive = false, BeaconLocator = "", Region = 1 },
                        new Beacons { IPAddress = "89.117.21.40", Name = "Lavender Beacon V2", Port = Globals.Port + 1 + 20000, BeaconUID = "LavenderBeaconV2", DefaultBeacon = true, AutoDeleteAfterDownload = true, FileCachePeriodDays = 2, IsPrivateBeacon = false, SelfBeacon = false, SelfBeaconActive = false, BeaconLocator = "", Region = 1},
                        new Beacons { IPAddress = "209.126.11.92", Name = "Rose Beacon V2", Port = Globals.Port + 1 + 20000, BeaconUID = "RoseBeaconV2", DefaultBeacon = true, AutoDeleteAfterDownload = true, FileCachePeriodDays = 2, IsPrivateBeacon = false, SelfBeacon = false, SelfBeaconActive = false, BeaconLocator = "", Region = 1},
                        new Beacons { IPAddress = "149.102.144.58", Name = "Lupin Beacon V2", Port = Globals.Port + 1 + 20000, BeaconUID = "LupinBeaconV2", DefaultBeacon = true, AutoDeleteAfterDownload = true, FileCachePeriodDays = 2, IsPrivateBeacon = false, SelfBeacon = false, SelfBeaconActive = false, BeaconLocator = "", Region = 2},
                        new Beacons { IPAddress = "194.233.77.39", Name = "Orchid Beacon V2", Port = Globals.Port + 1 + 20000, BeaconUID = "OrchidBeaconV2", DefaultBeacon = true, AutoDeleteAfterDownload = true, FileCachePeriodDays = 2, IsPrivateBeacon = false, SelfBeacon = false, SelfBeaconActive = false, BeaconLocator = "", Region = 2},
                        new Beacons { IPAddress = "185.188.249.117", Name = "Lotus Beacon V2", Port = Globals.Port + 1 + 20000, BeaconUID = "LotusBeaconV2", DefaultBeacon = true, AutoDeleteAfterDownload = true, FileCachePeriodDays = 2, IsPrivateBeacon = false, SelfBeacon = false, SelfBeaconActive = false, BeaconLocator = "", Region = 2},
                        new Beacons { IPAddress = "154.26.155.35", Name = "Snapdragon Beacon V2", Port = Globals.Port + 1 + 20000, BeaconUID = "SnapdragonBeaconV2", DefaultBeacon = true, AutoDeleteAfterDownload = true, FileCachePeriodDays = 2, IsPrivateBeacon = false, SelfBeacon = false, SelfBeaconActive = false, BeaconLocator = "", Region = 2}
                    };

                    foreach (var beacon in beaconList)
                    {
                        beacon.BeaconLocator = Beacons.CreateBeaconLocator(beacon);
                        Beacons.DeleteBeacon(beacon);
                    }

                    Beacons.CreateDefaultBeaconFile();
                    var nBeaconList = Beacons.ReadBeaconFile();

                    if(nBeaconList.Any())
                    {
                        foreach (var beacon in nBeaconList)
                        {
                            beacon.BeaconLocator = Beacons.CreateBeaconLocator(beacon);
                        }
                    }
                    Beacons.SaveBeaconList(nBeaconList);


                }
                else
                {
                    //add testnet beacons
                    if(Globals.IsCustomTestNet)
                    {
                        List<Beacons> beaconList = new List<Beacons>
                        {
                            new Beacons { IPAddress = "3.136.200.172", Name = "Lily Beacon Marigold", Port = Globals.Port + 1 + 20000, BeaconUID = "LilyBeacon", DefaultBeacon = true, AutoDeleteAfterDownload = true, FileCachePeriodDays = 2, IsPrivateBeacon = false, SelfBeacon = false, SelfBeaconActive = false, BeaconLocator = "", Region = 1 },
                            new Beacons { IPAddress = "3.142.215.167", Name = "Lotus Beacon Marigold", Port = Globals.Port + 1 + 20000, BeaconUID = "LotusBeaconV2", DefaultBeacon = true, AutoDeleteAfterDownload = true, FileCachePeriodDays = 2, IsPrivateBeacon = false, SelfBeacon = false, SelfBeaconActive = false, BeaconLocator = "", Region = 1 },
                        };

                        foreach (var beacon in beaconList)
                        {
                            beacon.BeaconLocator = Beacons.CreateBeaconLocator(beacon);
                        }

                        Beacons.SaveBeaconList(beaconList);
                    }
                    else
                    {
                        List<Beacons> beaconList = new List<Beacons>
                        {
                            new Beacons { IPAddress = "40.160.225.225", Name = "Lily Beacon TESTNET", Port = Globals.Port + 1 + 20000, BeaconUID = "LilyBeacon", DefaultBeacon = true, AutoDeleteAfterDownload = true, FileCachePeriodDays = 2, IsPrivateBeacon = false, SelfBeacon = false, SelfBeaconActive = false, BeaconLocator = "", Region = 1 },
                            new Beacons { IPAddress = "40.160.233.196", Name = "Lotus Beacon V2 TESTNET", Port = Globals.Port + 1 + 20000, BeaconUID = "LotusBeaconV2", DefaultBeacon = true, AutoDeleteAfterDownload = true, FileCachePeriodDays = 2, IsPrivateBeacon = false, SelfBeacon = false, SelfBeaconActive = false, BeaconLocator = "", Region = 1 },
                        };

                        foreach (var beacon in beaconList)
                        {
                            beacon.BeaconLocator = Beacons.CreateBeaconLocator(beacon);
                        }

                        Beacons.SaveBeaconList(beaconList);
                    }
                    
                }
            }         
        }

        internal static async Task ClearStaleMempool()
        {
            bool memTxDeleted = false;
            var pool = TransactionData.GetPool();
            if(pool.Count() > 0)
            {
                var poolList = pool.FindAll().ToList();
                var leftThePool = new List<string?>();
                poolList.ForEach(SenderWaitingLimit.Remember);
                poolList.ForEach(MempoolSizeUtility.ReadAhead);
                foreach(var tx in poolList)
                {
                    var time = tx.Timestamp;
                    var currentTime = TimeUtil.GetTime();
                    var timeDiff = currentTime - time;
                    var minuteDiff = timeDiff / 60M;

                    var removed = false;
                    if(minuteDiff > 60.0M)
                    {
                        removed |= pool.DeleteManySafe(x => x.Hash == tx.Hash) > 0;
                        memTxDeleted = true;
                    }

                    // A reserve's Recover() whose recovery signature is past its ten minutes, or a CallBack() of a payment that
                    // has settled: this node takes neither into a pool or a proposal. (A block may still carry such a Recover()
                    // for a while: from Globals.PathAuditRulesHeight a block judges its age with a 300-second margin.)
                    if (MempoolEvictionUtility.PastItsDeadline(tx, currentTime))
                    {
                        // A reserve's transaction: the reserve's wallet balance, which counted its fee if this node sent it, is
                        // worked out again below (TransactionData.ReconcileReserveWallets), as an ordinary account's is.
                        removed |= pool.DeleteManySafe(x => x.Hash == tx.Hash) > 0;
                    }

                    if(tx.TransactionRating == TransactionRating.F)
                    {
                        removed |= pool.DeleteManySafe(x => x.Hash == tx.Hash) > 0;
                        memTxDeleted = true;
                    }

                    if (removed)
                    {
                        MempoolEvictionUtility.NoteRemoved(tx); // off admission's byte total, only for a row this pass deleted
                        leftThePool.Add(tx.FromAddress);
                    }
                }

                DbContext.DB.Checkpoint();
                // A reserve of this wallet among the senders of what left: its balances worked out again, once each.
                await TransactionData.ReconcileReserveWallets(leftThePool);
            }

            if(memTxDeleted == true)
            {
                var accounts = AccountData.GetAccounts();
                if (accounts.Count() > 0)
                {
                    var accountList = accounts.FindAll().ToList();
                    foreach(var account  in accountList)
                    {
                        var stateTrei = StateData.GetSpecificAccountStateTrei(account.Address);
                        if(stateTrei != null)
                        {
                            account.Balance = stateTrei.Balance;
                            accounts.UpdateSafe(account);
                        }
                    }
                }
            }
        }

        internal static void SetValidator()
        {
            var accounts = AccountData.GetAccounts();
            if(Globals.IsTestNet == true)
            {
                var myAccountTest = accounts.FindOne(x => x.IsValidating == true);
                if (myAccountTest != null)
                {
                    Globals.ValidatorAddress = myAccountTest.Address;
                    Globals.ValidatorPublicKey = myAccountTest.PublicKey;
                }
            }
            var myAccount = accounts.FindOne(x => x.IsValidating == true && x.Address != Globals.GenesisAddress);
            if (myAccount != null)
            {
                Globals.ValidatorAddress = myAccount.Address;
                Globals.ValidatorPublicKey = myAccount.PublicKey;
            }

            // Derive Base address if validator was found
            if (!string.IsNullOrEmpty(Globals.ValidatorAddress))
            {
                Bitcoin.Services.ValidatorEthKeyService.TryInitializeGlobalsValidatorBaseAddress();
                if (!string.IsNullOrEmpty(Globals.ValidatorBaseAddress))
                {
                    LogUtility.Log($"[vBTC Bridge V2] Validator Base Address: {Globals.ValidatorBaseAddress}", "StartupService.SetValidator()");
                    Console.WriteLine($"[vBTC Bridge V2] Validator Base Address: {Globals.ValidatorBaseAddress}");
                }
            }
        }

        internal static void SetConfigValidator() => VerifiedXCore.Utilities.SafeTask.Forget(SetConfigValidatorAsync(), "StartupService.SetConfigValidator");

        private static async Task SetConfigValidatorAsync()
        {
            var address = Globals.ConfigValidator;
            var uname = Globals.ConfigValidatorName;
            var accounts = AccountData.GetAccounts();
            var myAccount = accounts.FindOne(x => x.Address == address);
            if (myAccount != null && myAccount.IsValidating != true)
            {
                var valResult = await ValidatorService.StartValidating(myAccount, uname, true);
                Globals.ValidatorAddress = myAccount.Address;
                Globals.ValidatorPublicKey = myAccount.PublicKey;

                // Derive Base address after config validator is set
                Bitcoin.Services.ValidatorEthKeyService.TryInitializeGlobalsValidatorBaseAddress();
                if (!string.IsNullOrEmpty(Globals.ValidatorBaseAddress))
                {
                    LogUtility.Log($"[vBTC Bridge V2] Validator Base Address: {Globals.ValidatorBaseAddress}", "StartupService.SetConfigValidator()");
                    Console.WriteLine($"[vBTC Bridge V2] Validator Base Address: {Globals.ValidatorBaseAddress}");
                }
            }
        }

        public static async Task UpdateBenchIpAndSigners()
        {
            while(!string.IsNullOrEmpty(Globals.ValidatorAddress))
            {
                foreach(var node in Globals.AdjNodes.Values.Where(x => x.IsConnected))
                {
                    try
                    {
                        var benchDb = AdjBench.GetBench();
                        var Result = await node.InvokeAsync<string>("IpAddresses", args: new object?[] { }, () => new CancellationTokenSource(8000).Token);
                        var CurrentBench = JsonConvert.DeserializeObject<AdjBench[]>(Result);
                        foreach (var bench in CurrentBench)
                        {
                            if (Globals.AdjBench.TryGetValue(bench.RBXAddress, out var cachedBench))
                            {
                                if (cachedBench.IPAddress != bench.IPAddress)
                                {
                                    cachedBench.IPAddress = bench.IPAddress;
                                    var dbBench = benchDb.FindOne(x => x.RBXAddress == bench.RBXAddress);
                                    dbBench.IPAddress = bench.IPAddress;
                                    benchDb.UpdateSafe(dbBench);
                                }
                            }
                        }

                        var Result2 = await Globals.AdjNodes.Values.FirstOrDefault().Connection?.InvokeCoreAsync<string>("SignerInfo", args: new object?[] { }, new CancellationTokenSource(8000).Token);
                        var CurrentSigners = JsonConvert.DeserializeObject<Signer[]>(Result2);
                        foreach (var signer in CurrentSigners.Where(x => Globals.AdjBench.ContainsKey(x.Address)))
                            if (Signer.Signers.TryAdd((signer.Address, signer.StartHeight), signer.EndHeight))
                            {
                                Signer.GetSigners().InsertSafe(signer);
                            }

                        break;
                    }
                    catch
                    {
                    }
                }

                await Task.Delay(new TimeSpan(1, 0, 0));
            }
        }

        internal static async Task GetAdjudicatorPool()
        {
            if (Globals.AdjudicateAccount != null)
                return;

            var account = AccountData.GetLocalValidator();
            if(account == null) return;
            var validators = Validators.Validator.GetAll();
            var validator = validators.FindOne(x => x.Address == account.Address);
            if (validator == null)
                return;
            
            var time = TimeUtil.GetTime().ToString();
            var signature = SignatureService.ValidatorSignature(validator.Address + ":" + TimeUtil.GetTime());

            foreach(var signer in Globals.Signers) // use to populate database, pull from database
            {

                if (Globals.AdjBench.TryGetValue(signer.Key, out var bench))
                {                    
                    var url = "http://" + bench.IPAddress + ":" + Globals.Port + "/adjudicator";
                    //if (await P2PClient.ConnectAdjudicator(url, validator.Address, time, validator.UniqueName, signature))
                    //{
                    //    _ = UpdateBenchIpAndSigners();
                    //    break;
                    //}                    
                }

            }                       
        }

        internal static async Task SetLeadAdjudicator()
        {
            var adjudicatorLead = Adjudicators.AdjudicatorData.GetLeadAdjudicator();
            if(adjudicatorLead != null)
            {
                Globals.LeadAdjudicator = adjudicatorLead;
            }
            else
            {
                Globals.LeadAdjudicator = await P2PClient.GetLeadAdjudicator();
            }
        }

        internal static void CheckLastBlock()
        {
            try
            {
                //var lastBlock = BlockchainData.GetLastBlock();
                //var worldTrei = WorldTrei.GetWorldTreiRecord();
                //if (lastBlock != null && worldTrei != null)
                //{
                //    if (worldTrei.StateRoot != lastBlock.StateRoot)
                //    {
                //        //redownload old block and check the state trei from transactions to see if any were affected and need to be modified.
                //    }
                //}
                
            }
            catch(Exception ex)
            {
                //blocks most likely null
            }
            
        }
        internal static void StartupMemBlocks()
        {
            var blockChain = BlockchainData.GetBlocks();
            TxHashGuard.Load(blockChain.Find(LiteDB.Query.All("Height", LiteDB.Query.Descending)));
        }

        internal static void StartupMemMultiTransfer()
        {
            var startHeight = Globals.LastBlock.Height;
            if (startHeight < 7500)
                return;

            int count = 0;
            while(count < 7500)
            {
                count++;
                try
                {
                    var blocks = BlockchainData.GetBlocks();
                    var height = Convert.ToInt32(Globals.LastBlock.Height) - count;
                    bool resultFound = false;

                    var block = blocks.Query().Where(x => x.Height == height).FirstOrDefault();
                    if (block != null)
                    {
                        var txs = block.Transactions.ToList();
                        if (txs.Count == 1)
                            continue;

                        var tknzTxs = txs.Where(x => x.TransactionType == TransactionType.TKNZ_TX).ToList();

                        if (!tknzTxs.Any())
                            continue;

                        foreach (var tx in tknzTxs)
                        {
                            var txData = tx.Data;

                            string scUID = "";
                            string function = "";
                            bool skip = false;
                            JToken? scData = null;
                            try
                            {
                                var scDataArray = JsonConvert.DeserializeObject<JArray>(tx.Data);
                                scData = scDataArray[0];

                                function = (string?)scData["Function"];
                                scUID = (string?)scData["ContractUID"];
                                skip = true;
                            }
                            catch { }

                            try
                            {
                                if (!skip)
                                {
                                    var jobj = JObject.Parse(txData);
                                    scUID = jobj["ContractUID"]?.ToObject<string?>();
                                    function = jobj["Function"]?.ToObject<string?>();
                                }
                            }
                            catch { }

                            if (!string.IsNullOrWhiteSpace(function))
                            {
                                if (function == "TransferCoinMulti()")
                                {
                                    var jobj = JObject.Parse(txData);
                                    var signatureInput = jobj["SignatureInput"]?.ToObject<string?>();
                                    if (signatureInput != null)
                                        Globals.MemMutliTransfers.TryAdd(signatureInput, block.Timestamp);
                                }
                            }
                        }
                    }
                }
                catch { }
            }
        }

        internal static void StartupBlockHashes()
        {
            var blockChain = BlockchainData.GetBlocks();
            Globals.BlockHashes = new ConcurrentDictionary<long, string>(
                blockChain.Find(LiteDB.Query.All("Height", LiteDB.Query.Descending)).Take(400)
                    .Select(x => new { x.Hash, x.Height })
                    .ToDictionary(x => x.Height, x => x.Hash)
                );
        }
        
        public static async Task EstablishBeaconReference()
        {
            var beaconRef = BeaconReference.GetBeaconReference();
            if(beaconRef != null)
            {
                var beaconRefRecord = beaconRef.FindAll();
                if(beaconRefRecord.Count() > 0)
                {
                    var rec = beaconRefRecord.First();
                    Globals.BeaconReference = rec;
                }
                else
                {
                    string reference = "";

                    var chars = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";
                    var stringChars = new char[16];
                    var random = new Random();

                    for (int i = 0; i < stringChars.Length; i++)
                    {
                        stringChars[i] = chars[random.Next(chars.Length)];
                    }

                    var finalString = new string(stringChars);
                    reference = finalString;

                    BeaconReference br = new BeaconReference {
                        Reference = reference,
                        CreateDate = DateTime.UtcNow
                    };

                    var path = GetPathUtility.GetBeaconPath();
                    var fileExist = File.Exists(path + "beacon_ref.bak");
                    if (!fileExist)
                    {
                        BeaconReference.SaveBeaconReference(br);
                        File.AppendAllText(path + "beacon_ref.bak", reference);
                    }
                    else
                    {
                        string text = File.ReadAllText(path + "beacon_ref.bak");
                        br.Reference = text;
                        BeaconReference.SaveBeaconReference(br, true);
                    }

                    Globals.BeaconReference = br;
                }
            }
            
        }
        /// <summary>
        /// How long the startup sync loop waits, with only 1 or 2 peers reporting a height and a tip 90 s old or more, before
        /// a testnet node or a caster goes back to measuring against the network height alone. Test seam.
        /// </summary>
        internal static long FewPeersWaitSeconds = 60;

        /// <summary>How long the startup sync loop waits before asking its peers again when it was not synced and had nothing to download.</summary>
        private const int SyncRecheckMs = 1_000;

        /// <summary>
        /// The startup sync loop: downloads from its peers until the node is within 2 blocks of the network height
        /// (<see cref="P2PClient.NetworkHeight"/>) with a tip under 90 s old, or, on testnet or a caster, with 3 or more peers
        /// reporting a height or after <see cref="FewPeersWaitSeconds"/> straight with 1 or 2 reporting and an older tip; or
        /// until no peer has reported for a bounded wait, or a resync begins (<see cref="Globals.IsResyncing"/>).
        /// </summary>
        internal static async Task CatchUpAtStart()
        {
            var download = true;
            var noPeerIterations = 0;
            const int noPeerExitIterations = 12; // ~60s at 5s per iteration
            long fewPeersSince = -1; // since when (Environment.TickCount64, ms) only 1 or 2 peers have reported, with an old tip
            var fewPeersWaitLogged = false;
            while (download) //this will loop forever till download happens
            {
                if (Globals.IsResyncing)
                    break;
                if (!await P2PClient.ArePeersConnected())
                    fewPeersSince = -1; // no peer connected at all: the wait for 1 or 2 starts again once one is

                DateTime startTime = DateTime.UtcNow;
                var result = await P2PClient.GetCurrentHeight();
                if (result.Item1)
                {
                    ConsoleWriterService.Output($"Block downloads started on: {startTime.ToLocalTime()}");
                    LogUtility.Log("Block downloads started.", "DownloadBlocksOnStart()-if");
                    if(Globals.UseV2BlockDownload)
                        await BlockDownloadService.GetAllBlocksV2();
                    else
                        await BlockDownloadService.GetAllBlocks();

                }

                var highestReportedBlock = Globals.Nodes.Values.OrderByDescending(x => x.NodeHeight).FirstOrDefault();

                if (highestReportedBlock == null)
                {
                    // No connected peer is reporting a height. On a coordinated cold start
                    // (whole network down, seed casters restarting together) there may be
                    // nobody to sync from — a node alone at its own tip IS synced with its
                    // chain, and holding IsChainSynced false here deadlocks the bootstrap
                    // path (stall detection requires IsChainSynced). Exit after a bounded
                    // wait; if peers appear later, normal download/broadcast catch-up runs.
                    fewPeersSince = -1;
                    noPeerIterations++;
                    if (noPeerIterations >= noPeerExitIterations)
                    {
                        ConsoleWriterService.Output("No peers reporting a height after bounded wait — treating local tip as synced (cold start).");
                        LogUtility.Log($"DownloadBlocksOnStart: no peers after {noPeerIterations} checks — exiting sync loop at local height {Globals.LastBlock.Height}.", "DownloadBlocksOnStart()-noPeers");
                        VreeElection.StartedUnsure();
                        download = false;
                        continue;
                    }
                    await Task.Delay(5000);
                    continue;
                }
                noPeerIterations = 0;
                // One read of the peers' reports for both the network height and the count of peers reporting.
                var reported = Globals.Nodes.Values.Select(x => x.NodeHeight).ToList();
                // The height at least two peers report: one peer claiming more does not keep the node from being synced.
                var networkHeight = P2PClient.NetworkHeight(reported);

                var lastBlock = Globals.LastBlock;
                var currentTimestamp = TimeUtil.GetTime(-90);

                // The wait for 1 or 2 peers runs only while exactly that many report a height and the tip is old.
                var tipIsFresh = lastBlock.Timestamp >= currentTimestamp;
                var reporting = reported.Count(h => h >= 0);
                // The wait is timed on a clock the system time cannot move; the tip's age stays on the system time.
                var nowMs = Environment.TickCount64;
                if (!tipIsFresh && reporting >= 1 && reporting <= 2)
                {
                    if (fewPeersSince < 0)
                        fewPeersSince = nowMs;
                }
                else
                    fewPeersSince = -1;

                if ((lastBlock.Height - 5) > networkHeight)
                    continue;

                // Coordinated cold start on MAINNET: the chain is halted so the tip is hours old,
                // IsTestNet is false, and BlockCasters is empty this early in startup (IsBlockCaster
                // false). If leftover peers are still online and reporting a height, the no-peer
                // exit above never fires either, so a seed spun here forever and never became
                // IsChainSynced — which stall detection requires — so bootstrap never started.
                // A seed caster at (or within 2 of) the highest reported height IS synced.
                // With an old tip, testnet nodes and casters also need 3 or more peers reporting a height, or 1 or 2 reporting for
                // FewPeersWaitSeconds straight: the network height of two peers is the lower report, so one peer at the node's own
                // height or a sibling restarted with it would otherwise let a node far behind count as synced.
                var fewPeersWaitOver = fewPeersSince >= 0 && nowMs - fewPeersSince >= FewPeersWaitSeconds * 1000;
                var trustedRole = Globals.IsTestNet || Globals.IsBlockCaster || Globals.IsLocalBootstrapCaster;
                if (fewPeersWaitOver && trustedRole && !fewPeersWaitLogged)
                {
                    fewPeersWaitLogged = true;
                    var waitedSeconds = (nowMs - fewPeersSince) / 1000;
                    ConsoleWriterService.Output($"Only {reporting} peer(s) reporting a height for {waitedSeconds}s with an old tip — measuring against the network height alone.");
                    LogUtility.Log($"DownloadBlocksOnStart: {reporting} peer(s) reporting for {waitedSeconds}s, tip {lastBlock.Height} is {TimeUtil.GetTime() - lastBlock.Timestamp}s old — measuring against network height {networkHeight} alone.", "DownloadBlocksOnStart()-fewPeers");
                }
                // Peers ahead of a node that waits at the end of a committee's term (TermEnd) are on a branch it does not follow.
                if(TermEnd.StillWaits() || ((tipIsFresh || (trustedRole && (reporting >= 3 || fewPeersWaitOver))) && (lastBlock.Height + 2 >= networkHeight)))
                {
                    DateTime endTime = DateTime.UtcNow;
                    ConsoleWriterService.Output($"Block downloads finished on: {endTime.ToLocalTime()}");
                    LogUtility.Log("Block downloads finished.", "DownloadBlocksOnStart()-else");
                    if (!tipIsFresh) VreeElection.StartedUnsure();
                    download = false; //exit the while.                
                    var accounts = AccountData.GetAccounts();
                    var accountList = accounts.FindAll().ToList();
                    if (accountList.Count() > 0)
                    {
                        var stateTrei = StateData.GetAccountStateTrei();
                        foreach (var account in accountList)
                        {
                            var stateRec = stateTrei.FindOne(x => x.Key == account.Address);
                            if (stateRec != null)
                            {
                                account.Balance = stateRec.Balance;
                                accounts.UpdateSafe(account);//updating local record with synced state trei
                            }
                        }
                    }

                }
                else if (!result.Item1)
                    await Task.Delay(SyncRecheckMs); // nothing to download: wait before asking the peers again
            }
        }

        // Trust a missing status only when a populated account table was actually read.
        private static long AccountsAtStart()
        {
            try { return StateData.GetAccountStateTrei().Count(); }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"[STARTUP] Account count unavailable, trying a snapshot instead: {ex.Message}", "StartupService.DownloadBlocksOnStart");
                return 0;
            }
        }

        // A recovery rewrites the state without the block lock, once it has waited for the block under way. One that begins while
        // the lock is held waits for it the same way, so the lock taken with none running keeps both out. It is let go while one
        // runs: the recovery's own blocks need it.
        private static async Task TakeBlockLockOutsideRecoveryAsync()
        {
            var gate = BlockValidatorService.ValidateBlockSemaphore;
            var lastLog = Environment.TickCount64;
            while (true)
            {
                if (await gate.WaitAsync(30_000))
                {
                    if (!ForkRecoveryUtility.IsRecoveryInProgress) return;
                    gate.Release();
                    await Task.Delay(100);
                }
                if (Environment.TickCount64 - lastLog < 30_000) continue;
                LogUtility.Log("[STARTUP] Waiting for a block or a recovery to finish before checking what is stored.", "StartupService.DownloadBlocksOnStart");
                lastLog = Environment.TickCount64;
            }
        }

        // Startup gets one chance to restore. A long validation can still be applying a
        // stored block, so keep the interlock across every wait and the restore itself.
        private static async Task<(long Target, bool Restored)?> RestoreAtStartAsync()
        {
            const string caller = "StartupService.DownloadBlocksOnStart";
            var lastLog = Environment.TickCount64;
            while (!ForkRecoveryUtility.TryEnterRecovery())
            {
                await Task.Delay(100);
                if (Environment.TickCount64 - lastLog < 30_000) continue;
                LogUtility.Log("[STARTUP] Waiting for recovery to finish before checking the state again.", caller);
                lastLog = Environment.TickCount64;
            }
            try
            {
                while (!await ForkRecoveryUtility.DrainValidationAsync())
                    LogUtility.Log("[STARTUP] Waiting for block validation to finish before restoring state.", caller);

                // A competing recovery or the last block may have fixed the state or moved
                // the tip. Respect a stop that now requires the operator, too.
                if (StateTreiStatusService.CannotBeRead()) return null;
                var status = StateTreiStatusService.GetStatus();
                var target = BlockchainData.GetLastBlock()?.Height;
                if (target == null || status?.IsSynced == true || status?.SlashDigestOutvoted != null) return null;
                if (status == null && AccountsAtStart() > 0) return null;

                var reason = status == null
                    ? "no StateTreiStatus record found and state trie is EMPTY (wiped or never built)"
                    : $"IsSynced=false (last failure: {status.LastFailureReason ?? "unknown"})";
                ConsoleWriterService.Output($"[STARTUP] State trie integrity check FAILED: {reason}");
                LogUtility.Log($"[STARTUP] State trie not synced: {reason}. Attempting snapshot restore at height {target}.", caller);
                SnapshotRestoreUtility.RecallStateDestroyed();
                return (target.Value, await SnapshotRestoreUtility.TryRestoreAsync(target.Value));
            }
            finally { ForkRecoveryUtility.ExitRecovery(); }
        }

        internal static async Task DownloadBlocksOnStart()
        {
            // ═══════════════════════════════════════════════════════════════
            // STATE TRIE INTEGRITY CHECK: Before downloading any blocks, verify
            // the state trie is in a consistent state. If the StateTreiStatus
            // record is missing (wiped DB) or IsSynced=false (failed rebuild),
            // run a full ResetTreis BEFORE attempting to sync blocks.
            // Without this, the node will download blocks, fail TX validation
            // on every one ("new account with no balance"), and spam errors.
            // ═══════════════════════════════════════════════════════════════
            try
            {
                // Only check if we have blocks to rebuild from (not a fresh install)
                var blockCount = BlockchainData.GetBlocks().Count();
                if (blockCount > 0)
                {
                    if (StateData.StateAppliedThrough < 0 || LastBlockIsOpen)
                    {
                        // The record of the state could not be read when the tip was (or says a repair did not end): asked again.
                        await StateTreiStatusService.WaitForTheRecordAsync();
                        if (await BlockValidatorService.ValidateBlockSemaphore.WaitAsync(0)) // no block is being applied meanwhile; else the next one sets it
                        {
                            try
                            {
                                StateData.SeedStateAppliedThroughAtStart();
                                if (LastBlockIsOpen) await FinishLastBlockInTheLockAsync();
                            }
                            finally { BlockValidatorService.ValidateBlockSemaphore.Release(); }
                        }
                    }

                    // Blocks can arrive while the node starts. These steps judge what is stored by the tip, or by rows a block writes one
                    // after the other, so none is applied or taken back meanwhile: the next block waits for them, and they for one under way.
                    await TakeBlockLockOutsideRecoveryAsync();
                    try
                    {
                        StateSnapshotService.ResetAfterFormatChange();
                        var storedTip = BlockchainData.GetLastBlock()?.Height;
                        if (storedTip != null)
                            StateSnapshotService.DropDeletionRecordsAbove(storedTip.Value);

                        // A burn a stop cut off between its writes is completed once, or the state flagged for a restore or rebuild.
                        if (SlashingEvidence.AnyDebitPending()) SlashingEvidence.CompletePendingBurns();

                        // The slashing digest's table must be the one the evidence rows give (a table written by a build without
                        // it, or restored from a slot without it, is not): otherwise the state is flagged for a restore or rebuild.
                        SlashDigest.CheckAgainstEvidence("at startup");
                    }
                    finally { BlockValidatorService.ValidateBlockSemaphore.Release(); }
                    StateSnapshotService.TryCheckpoint(); // after the lock: it can wait for a reader

                    var unread = StateTreiStatusService.CannotBeRead(); // (asked first: once it reads, so does what follows)
                    var treiStatus = StateTreiStatusService.GetStatus();
                    if (unread)
                    {
                        // It may say the state is good, or hold a mark that leaves the choice to the operator: nothing is restored.
                        ConsoleWriterService.Output("[STARTUP] ERROR: This node's record of its state cannot be read. Nothing is restored, and its state counts as one that misses writes until the record reads or the state is rebuilt ('rebuildstate').");
                        ErrorLogUtility.LogError("[STARTUP] The record of the state cannot be read; not restored automatically.", "StartupService.DownloadBlocksOnStart");
                        if (StateSnapshotService.HasValidSlot()) StateTreiStatusService.KeepFailureForTheNextStart();
                    }
                    else if (treiStatus?.SlashDigestOutvoted is { } outvoted)
                    {
                        // Outvoted on the slashing digest: the mark holds across the restart. No restore is chosen here; the
                        // operator rebuilds the state or restores a snapshot, and the node judges no block until then.
                        ConsoleWriterService.Output($"[STARTUP] ERROR: {outvoted} This node judges no block and signs nothing until the state is rebuilt ('rebuildstate') or restored ('revertblock=<height>').");
                        ErrorLogUtility.LogError($"[STARTUP] Outvoted on the slashing digest, not restored automatically: {outvoted}", "StartupService.DownloadBlocksOnStart");
                    }
                    else if (treiStatus == null || !treiStatus.IsSynced)
                    {
                        // Check if ResetTreis is already running (triggered by TX failure counter)
                        // If so, wait for it to finish instead of trying to start another one.
                        if (BlockRollbackUtility.IsResetTreisRunning)
                        {
                            ConsoleWriterService.Output("[STARTUP] State trie rebuild is already in progress. Waiting for it to complete...");
                            LogUtility.Log(
                                "[STARTUP] ResetTreis already running (triggered by TX failure counter). Waiting...",
                                "StartupService.DownloadBlocksOnStart");
                            
                            while (BlockRollbackUtility.IsResetTreisRunning)
                            {
                                await Task.Delay(5000); // Check every 5 seconds
                            }

                            ConsoleWriterService.Output("[STARTUP] State trie rebuild finished. Checking status...");

                            // Re-check status after rebuild completes
                            var postStatus = StateTreiStatusService.GetStatus();
                            if (postStatus != null && postStatus.IsSynced)
                            {
                                ConsoleWriterService.Output("[STARTUP] State rebuild completed successfully. Proceeding with block downloads.");
                                LogUtility.Log(
                                    $"[STARTUP] ResetTreis completed. State trie synced at height {postStatus.LastSyncedHeight}.",
                                    "StartupService.DownloadBlocksOnStart");
                            }
                            else
                            {
                                ConsoleWriterService.Output("[STARTUP] WARNING: State rebuild did not fully succeed. Will attempt again...");
                            }
                        }
                        else
                        {
                            // ═══════════════════════════════════════════════════════════════
                            // TRUST-ON-UPGRADE: a MISSING status record on a populated node is
                            // the normal first boot after updating from a build that never wrote
                            // one — NOT corruption. RunSettingChecks runs before this gate and
                            // writes an explicit IsSynced=false on improper shutdown, so a null
                            // record here means the previous (pre-upgrade) session shut down
                            // gracefully with state validated block-by-block by consensus.
                            // Forcing every updated node through a 45-min ResetTreis takes the
                            // fleet offline (silent block rejection during rebuild) for nothing.
                            // Sanity check: the account state trei must actually be populated —
                            // a wiped trei (deleted db file) must still rebuild.
                            // ═══════════════════════════════════════════════════════════════
                            bool trustedExistingState = false;
                            if (treiStatus == null)
                            {
                                var stateRecordCount = AccountsAtStart();

                                if (stateRecordCount > 0)
                                {
                                    StateTreiStatusService.SetSynced(Globals.LastBlock.Height);
                                    ConsoleWriterService.Output(
                                        $"[STARTUP] No StateTreiStatus record (first boot after update) — previous shutdown was clean and " +
                                        $"state trie is populated ({stateRecordCount:N0} accounts). Trusting existing state; baseline recorded at height {Globals.LastBlock.Height}.");
                                    LogUtility.Log(
                                        $"[STARTUP] TRUST-ON-UPGRADE: StateTreiStatus baseline recorded at height {Globals.LastBlock.Height} " +
                                        $"({stateRecordCount:N0} state records). Skipping rebuild.",
                                        "StartupService.DownloadBlocksOnStart");

                                    await StateSnapshotService.BootstrapAsync();
                                    trustedExistingState = true;
                                }
                            }

                            if (!trustedExistingState && await RestoreAtStartAsync() is { } attempt)
                            {
                                var (restoreTarget, restored) = attempt;
                                if (restored)
                                {
                                    ConsoleWriterService.Output($"[STARTUP] Snapshot restore complete at height {restoreTarget}. Proceeding with block downloads.");
                                    LogUtility.Log(
                                        $"[STARTUP] Snapshot restore succeeded at height {restoreTarget}.",
                                        "StartupService.DownloadBlocksOnStart");
                                }
                                else if (SnapshotRestoreUtility.StateDestroyedByFailedRestore)
                                {
                                    ConsoleWriterService.Output(
                                        $"[STARTUP] ERROR: A snapshot restore or state rebuild did not finish after wiping the state. This node will not validate blocks. " +
                                        $"Restart it with the 'rebuildstate' argument.");
                                    ErrorLogUtility.LogError(
                                        $"[STARTUP] Snapshot restore to {restoreTarget} failed after wiping the state; block validation is stopped until a rebuild.",
                                        "StartupService.DownloadBlocksOnStart");
                                }
                                else
                                {
                                    // NO AUTOMATIC REBUILD: the multi-hour genesis replay is
                                    // operator-only (start with the `rebuildstate` argument).
                                    // The node continues on its existing state — in the common
                                    // case (improper shutdown before the first snapshot existed)
                                    // that state is fine, consensus validates every block against
                                    // it, and the probation counter in BlockValidatorService
                                    // re-marks it synced after enough clean blocks so snapshot
                                    // protection resumes. Real corruption surfaces as TX failures
                                    // and is handled by the recovery paths.
                                    if (StateTreiStatusService.NeedsRepair())
                                        ConsoleWriterService.Output(
                                            $"[STARTUP] ERROR: The state is missing writes and no usable snapshot exists. Clean blocks do not bring them back: restart this node with the 'rebuildstate' argument.");
                                    else ConsoleWriterService.Output(
                                        $"[STARTUP] WARNING: State trie is flagged unverified and no usable snapshot exists. " +
                                        $"Continuing on existing state — snapshots will resume automatically after clean block validation. " +
                                        $"If this node shows persistent TX/balance errors, restart it with the 'rebuildstate' argument for a full rebuild.");
                                    ErrorLogUtility.LogError(
                                        $"[STARTUP] Unverified state with no usable snapshot at height {Globals.LastBlock.Height}. " +
                                        $"Automatic rebuild is disabled; running on existing state under probation. Manual option: 'rebuildstate' startup argument.",
                                        "StartupService.DownloadBlocksOnStart");
                                }
                            }
                        }
                    }
                    else
                    {
                        LogUtility.Log(
                            $"[STARTUP] State trie integrity check PASSED (synced at height {treiStatus.LastSyncedHeight}).",
                            "StartupService.DownloadBlocksOnStart");

                        // First run after upgrade: state is verified good but no snapshot slot
                        // exists yet — take the initial full snapshot now (no-op once slots exist).
                        await StateSnapshotService.BootstrapAsync();
                    }
                }
            }
            catch (Exception stateCheckEx)
            {
                ErrorLogUtility.LogError(
                    $"[STARTUP] State trie integrity check failed with exception: {stateCheckEx.Message}. Proceeding with block downloads.",
                    "StartupService.DownloadBlocksOnStart");
            }

            try
            {
                await CatchUpAtStart();
                if (!Globals.IsResyncing)
                {
                    Globals.StopAllTimers = false;
                    Globals.IsChainSynced = true;
                    // Counted now, not at the first signature: an elector is first asked when an election needs it.
                    SigningRecord.OnSynced(Globals.LastBlock.Height);

                    // FRESH-SYNC BASELINE: a wallet that built its state by validating every block
                    // from genesis never runs ResetTreis, so no StateTreiStatus record exists.
                    // Without one, the snapshot cycle's dirty-state gate blocks forever and the
                    // NEXT startup's integrity check would force a full ResetTreis. State built by
                    // full validation is as trustworthy as a replay — record the baseline now.
                    // (Never overwrites a Failed record: the startup gate resolved that before
                    // block downloads began.)
                    if (StateTreiStatusService.GetStatus() == null && Globals.LastBlock.Height > 0)
                    {
                        StateTreiStatusService.SetSynced(Globals.LastBlock.Height);
                        LogUtility.Log(
                            $"[STARTUP] Fresh-synced chain — StateTreiStatus baseline recorded at height {Globals.LastBlock.Height}.",
                            "StartupService.DownloadBlocksOnStart");
                    }

                    // PEER-DISCOVERY: After sync completes, re-run chain-based peer discovery
                    // with the most up-to-date blocks to find all active validators.
                    _ = Task.Run(() =>
                    {
                        try
                        {
                            PeerDiscoveryService.RunPostSyncDiscovery();
                        }
                        catch (Exception pdEx)
                        {
                            ErrorLogUtility.LogError($"Post-sync peer discovery failed: {pdEx.Message}", "StartupService.DownloadBlocksOnStart");
                        }
                    });

                    // VALIDATOR-REJOIN-FIX: Scan recent blocks for HEARTBEAT and REGISTER TXs
                    // to hydrate NetworkValidators from on-chain state. This runs BEFORE the
                    // liveness sweep so returning validators discovered from the blockchain
                    // are present before the sweep checks them.
                    _ = Task.Run(() =>
                    {
                        try
                        {
                            ScanRecentBlocksForValidators();
                        }
                        catch (Exception scanEx)
                        {
                            ErrorLogUtility.LogError($"VALIDATOR-REJOIN-SCAN failed: {scanEx.Message}", "StartupService.DownloadBlocksOnStart");
                        }
                    });

                    // POST-SYNC LIVENESS SWEEP: After sync completes, verify all NetworkValidators
                    // are actually online and running a compatible version. Remove offline/outdated ones.
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            await NetworkValidator.RunPostSyncLivenessSweep();
                        }
                        catch (Exception sweepEx)
                        {
                            LogUtility.Log($"Post-sync liveness sweep failed: {sweepEx.Message}", "StartupService.DownloadBlocksOnStartup");
                        }
                    });
                }
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Unknown Error: {ex.ToString()}", "StartupService.DownloadBlocksOnStart()");
            }
            finally
            {
                Globals.StopAllTimers = false;
            }
        }

        /// <summary>
        /// Flags a block store that does not hold every height from genesis once (<see cref="BlockchainData.BlockStoreGap"/>).
        /// A flagged node validates, produces and signs no block (BlockValidatorService, ConsensusCertificateHelper) until
        /// its store is rebuilt from peers: rules that read older blocks would give it verdicts of its own.
        /// </summary>
        internal static void CheckForDuplicateBlocks()
        {
            if (BlockchainData.BlockStoreGap() is not { } why) return;
            LogUtility.Log($"Block store damaged: {why}. This node validates and signs no block until it is re-synced.", "StartupService.CheckForDuplicateBlocks()");
            Console.WriteLine($"Block store damaged: {why}. Re-sync this node's blocks from peers; it validates and signs no block until then.");
            Globals.DatabaseCorruptionDetected = true;
        }

        internal static void ResetEntireChain()
        {
            var blockChain = BlockchainData.GetBlocks();

            var genesisBlock = BlockchainData.GetGenesisBlock();
            if(genesisBlock != null)
            {
                //put the old chain reference id here to reset chain for ALL nodes
                if (genesisBlock.ChainRefId == "t_Gi9RNxviAq1TmvuPZsZBzdAa8AWVJtNa7cm1dFaT4dWDbdqSNSTh")
                {
                    TransactionData.ClearMempool().GetAwaiter().GetResult();

                    var accounts = AccountData.GetAccounts();
                    var transactions = TransactionData.GetAll();
                    var stateTrei = StateData.GetAccountStateTrei();
                    var worldTrei = WorldTrei.GetWorldTrei();
                    var validators = Validators.Validator.GetAll();
                    var peers = Peers.GetAll();

                    var accountList = accounts.FindAll();
                    if (accountList.Count() > 0)
                    {
                        foreach (var account in accountList)
                        {
                            account.Balance = 0.0M;
                            account.IsValidating = false;
                            accounts.UpdateSafe(account);//resets balances to 0.
                        }
                    }
                    peers.DeleteAllSafe();
                    validators.DeleteAllSafe();
                    transactions.DeleteAllSafe();//delete all local transactions
                    stateTrei.DeleteAllSafe(); //removes all state trei data
                    worldTrei.DeleteAllSafe();  //removes the state trei
                    blockChain.DeleteAllSafe();//remove all blocks

                    try
                    {
                        DbContext.DB.Checkpoint();
                        DbContext.DB_AccountStateTrei.Checkpoint();
                        DbContext.DB_WorldStateTrei.Checkpoint();
                        DbContext.DB_Wallet.Checkpoint();
                        DbContext.DB_Peers.Checkpoint();
                    }
                    catch (Exception ex)
                    {
                        //error saving from db cache
                    }
                }
            }

            
        }
      

        internal static async Task UpdateSCOwnership()
        {
            // One copy read at a time, keeping only its id and the names of its features (all this pass looks at). A copy or V1 record
            // an earlier build saved under an id its code computed, longer than the chain can hold one under, goes; it is not kept
            // in the list.
            // Only their store ids and source paths are kept, not the ids themselves.
            var tooLong = new List<(long Id, string? Source)>();
            var scList = SmartContractMain.SmartContractData.GetCopySummaries(sc =>
            {
                // A draft made here and not minted yet (not published) is the user's own: never removed for its id.
                if (SmartContractMain.SmartContractData.IdTheChainCanHold(sc.SmartContractUID) || !sc.IsPublished) return true;
                tooLong.Add((sc.Id, SmartContractMain.SmartContractData.LocalSourcePath(sc.SmartContractUID)));
                return false;
            });
            foreach (var (id, source) in tooLong) SmartContractMain.SmartContractData.DeleteCopyById(id, source);
            var tooLongV1 = 0;
            List<TokenizedBitcoin>? vBTCList = null;
            if (TokenizedBitcoin.GetDb() is { } v1Records)
            {
                vBTCList = new List<TokenizedBitcoin>();
                // Each in a read of its own, and brought to its size before the next: a pass that ends early leaves less for the one after it.
                foreach (var id in WalletRecordPage.ScanIds(v1Records))
                {
                    if (v1Records.FindById(id) is not { } r) continue;
                    if (!SmartContractMain.SmartContractData.IdTheChainCanHold(r.SmartContractUID))
                    {
                        TokenizedBitcoin.DeleteRecordsById(new[] { id });
                        tooLongV1++;
                        continue;
                    }
                    vBTCList.Add(new TokenizedBitcoin { SmartContractUID = r.SmartContractUID });
                    TokenizedBitcoin.KeepBounded(r); // an earlier build's texts, cut once
                }
            }
            if (tooLong.Count + tooLongV1 > 0)
                SCLogUtility.Log($"Removed {tooLong.Count} copies and {tooLongV1} V1 records kept under ids no contract on the chain can have.", "StartupService.UpdateSCOwnership()");
            if(scList != null)
            {
                foreach(var sc in scList)
                {
                    var scUID = sc.SmartContractUID;
                    var scStateTreiRec = SmartContractStateTrei.GetSmartContractState(scUID);
                    if(scStateTreiRec != null)
                    {
                        var owner = scStateTreiRec.OwnerAddress;
                        if(owner != null)
                        {
                            var account = AccountData.GetSingleAccount(scStateTreiRec.OwnerAddress);
                            var resAccount = ReserveAccount.GetReserveAccountSingle(scStateTreiRec.OwnerAddress);

                            // In-flight reserve transfer: for 24h the state-trei owner is still the
                            // sending xRBX and NextOwner is the recipient. Never prune the recipient's
                            // local record — finalize flips ownership but does NOT recreate deleted
                            // local SCs, so pruning here loses the asset locally.
                            var nextOwnerLocal = scStateTreiRec.NextOwner != null &&
                                (AccountData.GetSingleAccount(scStateTreiRec.NextOwner) != null ||
                                 ReserveAccount.GetReserveAccountSingle(scStateTreiRec.NextOwner) != null);

                            if (account == null && resAccount == null && !nextOwnerLocal)
                            {
                                //not owner
                                if (sc.Features != null)
                                {
                                    if (sc.Features.Exists(x => x.FeatureName == FeatureName.Evolving))
                                    {
                                        if (scStateTreiRec != null)
                                        {
                                            if (scStateTreiRec.MinterAddress != null)
                                            {
                                                var evoOwner = AccountData.GetAccounts().FindOne(x => x.Address == scStateTreiRec.MinterAddress);
                                                if (evoOwner == null)
                                                {
                                                    SmartContractMain.SmartContractData.DeleteSmartContract(scUID);//deletes locally if they transfer it.
                                                }
                                            }
                                            else
                                            {
                                                SmartContractMain.SmartContractData.DeleteSmartContract(scUID);//deletes locally if they transfer it.
                                            }
                                        }
                                        else
                                        {
                                            SmartContractMain.SmartContractData.DeleteSmartContract(scUID);//deletes locally if they transfer it.
                                        }
                                    }
                                    if (sc.Features.Exists(x => x.FeatureName == FeatureName.Tokenization && x.FeatureName != FeatureName.Evolving))
                                    {
                                        SmartContractMain.SmartContractData.DeleteSmartContract(scUID);//deletes locally if they transfer it.
                                        TokenizedBitcoin.DeleteSmartContract(scUID);
                                    }
                                    else
                                    {
                                        SmartContractMain.SmartContractData.DeleteSmartContract(scUID);//deletes locally if they transfer it.
                                    }
                                }
                                else
                                {
                                    SmartContractMain.SmartContractData.DeleteSmartContract(scUID);//deletes locally if they transfer it.
                                }
                            }
                        }
                    }
                }
            }

            if(vBTCList != null)
            {
                foreach (var vBTC in vBTCList)
                {
                    var scUID = vBTC.SmartContractUID;
                    var scStateTreiRec = SmartContractStateTrei.GetSmartContractState(scUID);
                    if (scStateTreiRec != null)
                    {
                        var owner = scStateTreiRec.OwnerAddress;

                        var account = AccountData.GetSingleAccount(owner);
                        var resAccount = ReserveAccount.GetReserveAccountSingle(owner);
                        if (account == null && resAccount == null)
                        {
                            SmartContractMain.SmartContractData.DeleteSmartContract(scUID);//deletes locally if they transfer it.
                            TokenizedBitcoin.DeleteSmartContract(scUID);
                        }
                    }
                }
            }

            // vBTC V2 pass: prune stale local VBTCContractV2 rows (and their SC records) for
            // contracts this wallet neither owns, is about to own (NextOwner), nor holds a
            // ledger balance on. Stale rows are dangerous: balance pre-flight prefers the
            // LOCAL row's OwnerAddress, so a stale row can claim ownership (and with it the
            // BTC deposit balance) for an address the chain says is no longer owner.
            try
            {
                if (VBTCContractV2.GetDb()?.Count() > 0)
                {
                    // Taken before the accounts and the pending sends below, each with its contract's id: a record made after they are read is not
                    // judged by them, nor is one a restore puts under the store id of another that was there.
                    var vaultRecords = VBTCContractV2.RecordIds().ToList();
                    // Pending recipients can keep a record which the owner and ledger backfill will never visit.
                    VBTCContractV2.KeepAllBounded();
                    var localAddrs = new HashSet<string>(AccountData.GetAccounts().FindAll().Select(x => x.Address));
                    var rAccounts = ReserveAccount.GetReserveAccounts();
                    if (rAccounts != null)
                    {
                        foreach (var r in rAccounts)
                            localAddrs.Add(r.Address);
                    }

                    // Keep-reason: contracts with an IN-FLIGHT reserve balance send TO a local
                    // address. The ledger credit is deferred until unlock, so during the window
                    // the recipient is neither owner, NextOwner, nor a ledger holder — yet its
                    // local records must survive (nothing recreates them at finalize).
                    var inboundPending = new HashSet<string>();
                    try
                    {
                        var rtxDbPrune = ReserveTransactions.GetReserveTransactionsDb();
                        if (rtxDbPrune != null)
                        {
                            var pendingInbound = rtxDbPrune.Query().Where(x =>
                                x.TransactionType == TransactionType.VBTC_V2_TRANSFER &&
                                x.ReserveTransactionStatus == ReserveTransactionStatus.Pending).ToList();
                            foreach (var prtx in pendingInbound)
                            {
                                if (prtx.ToAddress == null || !localAddrs.Contains(prtx.ToAddress) || string.IsNullOrEmpty(prtx.Data))
                                    continue;
                                try
                                {
                                    var pj = Newtonsoft.Json.Linq.JObject.Parse(prtx.Data);
                                    var pScUID = pj["ContractUID"]?.ToObject<string>();
                                    if (!string.IsNullOrEmpty(pScUID))
                                        inboundPending.Add(pScUID);
                                }
                                catch { }
                            }
                        }
                    }
                    catch { }

                    foreach (var (recordId, vaultUid, _) in vaultRecords)
                    {
                        var scStateTreiRec = vaultUid == null ? null : SmartContractStateTrei.GetSmartContractState(vaultUid);
                        if (scStateTreiRec == null) continue; // it can be a vault made here whose creation is not mined yet

                        var ownerLocal = scStateTreiRec.OwnerAddress != null && localAddrs.Contains(scStateTreiRec.OwnerAddress);
                        var nextOwnerLocal = scStateTreiRec.NextOwner != null && localAddrs.Contains(scStateTreiRec.NextOwner);

                        bool holdsBalance = false;
                        if (!ownerLocal && !nextOwnerLocal &&
                            VerifiedXCore.Bitcoin.Attestation.VaultLedgerStore.HasRows(scStateTreiRec))
                        {
                            holdsBalance = localAddrs.Any(a => VerifiedXCore.Bitcoin.Attestation.VaultLedgerStore.Balance(scStateTreiRec, a) > 0);
                        }

                        if (!ownerLocal && !nextOwnerLocal && !holdsBalance && !inboundPending.Contains(vaultUid))
                        {
                            SmartContractMain.SmartContractData.DeleteSmartContract(vaultUid);
                            VBTCContractV2.DeleteRecord(recordId, vaultUid);
                            continue;
                        }
                        // One an address here owns: a record an earlier build left with the owner before a sale or a recovery.
                        if (ownerLocal) VBTCContractV2.FollowChainOwner(vaultUid, recordId);
                        // Balance holders and pending recipients keep their rows.
                        // (No owner re-sync for a vault owned elsewhere: consumers OR the state trei for ownership.)
                    }
                }
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"UpdateSCOwnership vBTC V2 pass failed: {ex.Message}", "StartupService.UpdateSCOwnership()");
            }
        }

        internal static void DisplayValidatorAddress()
        {
            var accounts = AccountData.GetAccounts();
            var myAccount = accounts.FindOne(x => x.IsValidating == true && x.Address != Globals.GenesisAddress);
            if (myAccount != null)
            {
                Globals.ValidatorAddress = myAccount.Address;
                Globals.ValidatorPublicKey = myAccount.PublicKey;
                LogUtility.Log("Validator Address set: " + Globals.ValidatorAddress, "StartupService:StartupPeers()");

                // Derive Base address immediately after validator address is confirmed
                Bitcoin.Services.ValidatorEthKeyService.TryInitializeGlobalsValidatorBaseAddress();
                if (!string.IsNullOrEmpty(Globals.ValidatorBaseAddress))
                {
                    LogUtility.Log($"[vBTC Bridge V2] Validator Base Address: {Globals.ValidatorBaseAddress}", "StartupService.DisplayValidatorAddress()");
                    Console.WriteLine($"[vBTC Bridge V2] Validator Base Address: {Globals.ValidatorBaseAddress}");
                }
            }
        }

        internal static async Task StartupMother()
        {
            while (true)
            {
                if (!Globals.ConnectToMother && !string.IsNullOrEmpty(Globals.MotherAddress))
                    return;
                var delay = Task.Delay(13000);
                try
                {
                    var url = "http://" + Globals.MotherAddress + ":" + Globals.Port + "/mother";
                    if (!P2PMotherClient.IsMotherConnected)
                        await P2PMotherClient.ConnectMother(url);

                    if(P2PMotherClient.IsMotherConnected)
                        await P2PMotherClient.SendMotherData();
                }
                catch (Exception ex)
                {
                    ErrorLogUtility.LogError($"Failed to send mother payload {ex.ToString()}", "StartupService.StartupMother()");
                }

                await delay;
            }
        }
        internal static async Task StartupPeers()
        {
            while (true)
            {
                if (Globals.AdjudicateAccount != null)
                    return;

                var startupCount = Globals.Nodes.Count / 2 + 1;
                var delay = Globals.Nodes.Count < startupCount ? Task.Delay(1000) : Task.Delay(10000);
                try
                {
                    // FIX: Periodically clear SkipPeers so temporarily-offline nodes can be retried.
                    // Without this, a bootstrap node that was offline at startup gets permanently
                    // skipped for the entire session.
                    PeerDiscoveryService.ClearSkipPeersIfDue();

                    var ConnectedCount = Globals.Nodes.Values.Where(x => x.IsConnected).Count();
                    if(ConnectedCount < Globals.MaxPeers)
                    {
                        // Step 1: Chain-based peer discovery — scan on-chain validator data
                        // to populate the Peers DB with known-good validator IPs.
                        // This is the primary discovery mechanism (no network calls needed).
                        PeerDiscoveryService.DiscoverPeersFromChain();

                        // Step 2: Try connecting to peers from the now-enriched Peers DB
                        await P2PClient.ConnectToPeers();

                        // Step 3: If still below MaxPeers, use peer gossip as fallback —
                        // ask connected nodes for their peer lists.
                        ConnectedCount = Globals.Nodes.Values.Where(x => x.IsConnected).Count();
                        if (ConnectedCount < Globals.MaxPeers)
                        {
                            var gossipAdded = await PeerDiscoveryService.RequestPeersFromConnectedNodes();
                            if (gossipAdded > 0)
                            {
                                // New peers discovered via gossip — try connecting again
                                await P2PClient.ConnectToPeers();
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine(ex.ToString());
                }

                await delay;
            }
        }



        internal static void StartupMenu()
        {
            Console.WriteLine("Wallet Started. Awaiting Command...");
        }

        internal static void MainMenu(bool noAccountMessage = false)
        {
            if (Globals.BasicCLI)
            {
                MainMenuBasic();
            }
            else
            {
                
                try
                {
                    Console.Clear();
                    Console.SetCursorPosition(Console.CursorLeft, Console.CursorTop);
                }
                catch { }
                

                if (Globals.IsTestNet != true)
                {
                    AnsiConsole.Write(
                    new FigletText("VFX Wallet")
                    .LeftJustified()
                    .Color(Color.Blue));
                }
                else
                {
                    if(Globals.IsCustomTestNet)
                    {
                        AnsiConsole.Write(
                        new FigletText($"VFX Wallet - {Globals.CustomTestNetName}")
                        .LeftJustified()
                        .Color(Color.Green));
                    }
                    else
                        AnsiConsole.Write(
                    new FigletText("VFX Wallet - TestNet")
                    .LeftJustified()
                    .Color(Color.Green));
                }

                if (Globals.IsTestNet != true)
                {
                    Console.WriteLine("VerifiedX Main Menu");
                }
                else
                {
                    Console.WriteLine("VerifiedX Main Menu **TestNet**");
                }
                Console.WriteLine("|======================================|");
                Console.WriteLine("| 1. Genesis Block (Check)             |");
                Console.WriteLine("| 2/2r/2hd. Create Account/Reserve/HD  |");
                Console.WriteLine("| 3/3r/3hd. Restore Account/Reserve/HD |");
                Console.WriteLine("| 4. Send Coins                        |");
                Console.WriteLine("| 5. Get Latest Block & Metrics        |");
                Console.WriteLine("| 6. Transaction History               |");
                Console.WriteLine("| 7. Wallet Address(es) Info           |");
                Console.WriteLine("| 8. Startup Masternode                |");
                Console.WriteLine("| 9. Search Block                      |");
                Console.WriteLine("| 10. Enable API (Turn On and Off)     |");
                Console.WriteLine("| 11. Stop Masternode                  |");
                Console.WriteLine("| 12. Import Smart Contract (disabled) |");
                Console.WriteLine("| 13. Voting                           |");
                Console.WriteLine("| 14. Exit                             |");
                Console.WriteLine("|======================================|");
                Console.WriteLine("|type /help for menu options           |");
                Console.WriteLine("|type /menu to come back to main area  |");
                Console.WriteLine("|type /btc to access the bitcoin menu  |");
                Console.WriteLine("|======================================|");
                if(Globals.IsWardenMonitoring)
                {
                    AnsiConsole.MarkupLine("|[blue]======================================[/]|");
                    AnsiConsole.MarkupLine("|[green]Warden is Monitoring[/]                  |");
                    AnsiConsole.MarkupLine("|[blue]======================================[/]|");
                }

                if (Globals.DuplicateAdjAddr)
                { Console.WriteLine("|Duplicate Address Found Validating!   |"); }
                if (Globals.DuplicateAdjIP)
                { Console.WriteLine("|Duplicate IPAddress Found Validating! |"); }
                if (Globals.NFTFilesReadyEPN)
                {
                    AnsiConsole.MarkupLine("[red]| NFT Files awaiting download!         |[/]");
                    AnsiConsole.MarkupLine("[red]| Please input encrypt password        |[/]");
                }
                if (!Globals.UpToDate)
                {
                    if(Globals.IsTestNet)
                    {
                        AnsiConsole.MarkupLine($"[blue]|Testnet Build - {Globals.CLIVersion}        |[/]");
                        AnsiConsole.MarkupLine($"[blue]|~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~|[/]");
                    }
                    else
                    {

                    }
                }
                else
                {
                    AnsiConsole.MarkupLine("[green]|         **CLI Is Up To Date**        |[/]");
                }

                if (noAccountMessage)
                {
                    Console.WriteLine("********************************************************************");
                    AnsiConsole.MarkupLine("[yellow]You do not have any accounts yet. Please choose option 2 to create a new account.[/]");
                }
                if (!Globals.TimeInSync)
                {
                    AnsiConsole.MarkupLine("********************************************************************");
                    AnsiConsole.MarkupLine("[red]|             **Time is out of sync**            |[/]");
                    AnsiConsole.MarkupLine("[red]|Please ensure your system clock is in sync      |[/]");
                    AnsiConsole.MarkupLine("[red]|You may experience issues with clock out of sync|[/]");
                }
                else
                {
                    AnsiConsole.MarkupLine("[green]| **Time Server shows time is synced** |[/]");
                }
                if (Globals.TimeSyncError)
                {
                    AnsiConsole.MarkupLine("********************************************************************");
                    AnsiConsole.MarkupLine("[red]|             **Failed to Sync Time**            |[/]");
                    AnsiConsole.MarkupLine("[red]|Please ensure your system clock is able to sync |[/]");
                    AnsiConsole.MarkupLine("[red]|You may experience issues with clock out of sync|[/]");
                }
                if (!string.IsNullOrEmpty(Globals.ValidatorAddress))
                {
                    AnsiConsole.MarkupLine("[blue]|          **Validator Active**        |[/]");
                    AnsiConsole.MarkupLine($"[blue]|  {Globals.ValidatorAddress}  |[/]");
                }
                if (Globals.IsBlockCaster)
                {
                    AnsiConsole.MarkupLine("[purple]|        **Block Caster Active**       |[/]");
                    AnsiConsole.MarkupLine($"[purple]|  Casters: {Globals.BlockCasters.Count}/{Globals.MaxBlockCasters}                        |[/]");
                }
                if(!Globals.MemoryOverload)
                {

                    AnsiConsole.MarkupLine($"[yellow]|            **Memory Usage**          |[/]");
                    AnsiConsole.MarkupLine($"[yellow]|               {Globals.CurrentMemory} MB              |[/]");
                }
                else
                {
                    AnsiConsole.MarkupLine($"[red]| *Memory Overload Restart Recommended*|[/]");
                    AnsiConsole.MarkupLine($"[red]|               {Globals.CurrentMemory} MB              |[/]");
                }
            }

            
        }

        internal static void MainMenuBasic(bool noAccountMessage = false)
        {
            try
            {
                Console.Clear();
                Console.SetCursorPosition(Console.CursorLeft, Console.CursorTop);
            }
            catch { }

            if (Globals.DuplicateAdjAddr)
            { Console.WriteLine("|Duplicate Address Found Validating!   |"); }
            if (Globals.DuplicateAdjIP)
            { Console.WriteLine("|Duplicate IPAddress Found Validating! |"); }
            if (Globals.NFTFilesReadyEPN)
            {
                AnsiConsole.MarkupLine("[red]| NFT Files awaiting download!         |[/]");
                AnsiConsole.MarkupLine("[red]| Please input encrypt password        |[/]");
            }
            if (!Globals.UpToDate)
            {
                AnsiConsole.MarkupLine("[red]|          **CLI Is Outdated**         |[/]");
                AnsiConsole.MarkupLine("[red]|Please type /update to download latest|[/]");
            }
            else
            {
                AnsiConsole.MarkupLine("[green]|         **CLI Is Up To Date**        |[/]");
            }

            if (noAccountMessage)
            {
                Console.WriteLine("********************************************************************");
                AnsiConsole.MarkupLine("[yellow]You do not have any accounts yet. Please choose option 2 to create a new account.[/]");
            }
            if (!Globals.TimeInSync)
            {
                AnsiConsole.MarkupLine("********************************************************************");
                AnsiConsole.MarkupLine("[red]|             **Time is out of sync**            |[/]");
                AnsiConsole.MarkupLine("[red]|Please ensure your system clock is in sync      |[/]");
                AnsiConsole.MarkupLine("[red]|You may experience issues with clock out of sync|[/]");
            }
            else
            {
                AnsiConsole.MarkupLine("[green]| **Time Server shows time is synced** |[/]");
            }
            if (Globals.TimeSyncError)
            {
                AnsiConsole.MarkupLine("********************************************************************");
                AnsiConsole.MarkupLine("[red]|             **Failed to Sync Time**            |[/]");
                AnsiConsole.MarkupLine("[red]|Please ensure your system clock able to sync    |[/]");
                AnsiConsole.MarkupLine("[red]|You may experience issues with clock out of sync|[/]");
            }
            if (!string.IsNullOrEmpty(Globals.ValidatorAddress))
            {
                AnsiConsole.MarkupLine("[blue]|          **Validator Active**        |[/]");
                AnsiConsole.MarkupLine($"[blue]|  {Globals.ValidatorAddress}  |[/]");
            }
            if (Globals.IsBlockCaster)
            {
                AnsiConsole.MarkupLine("[purple]|        **Block Caster Active**       |[/]");
                AnsiConsole.MarkupLine($"[purple]|  Casters: {Globals.BlockCasters.Count}/{Globals.MaxBlockCasters}                        |[/]");
            }
        }
    }
}
