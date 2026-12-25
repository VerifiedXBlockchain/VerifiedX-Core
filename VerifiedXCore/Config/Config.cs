using Microsoft.AspNetCore.Hosting.Server;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection.PortableExecutable;
using System.Text;
using System.Threading.Tasks;

namespace VerifiedXCore.Config
{
    public class Config
    {
        public int Port { get; set; }
        public int APIPort { get; set; }
		public bool TestNet { get; set; }
		public string? WalletPassword { get; set; }
		public bool AlwaysRequireWalletPassword { get; set; }
		public string? APIPassword { get; set; }
		public bool AlwaysRequireAPIPassword { get; set; }
		public string? ArbiterPassword { get; set; }
		public string? APICallURL { get; set; }
		public int WalletUnlockTime { get; set; }
		public long MaxBtcFeeRateSatPerVb { get; set; }
        public bool ChainCheckPoint { get; set; }
		public int ChainCheckPointInterval { get; set; }
        public int ChainCheckPointRetain { get; set; }
        /// <summary>Phase E: disaster-recovery override letting a lone seed bootstrap without 2-of-3 agreement.</summary>
        public bool ForceSoloBootstrap { get; set; }
		public string ChainCheckpointLocation { get; set; }
		public bool APICallURLLogging { get; set; }
		public string? ValidatorAddress { get; set; }
		public string ValidatorName { get; set; }
		public int NFTTimeout { get; set; }
		public bool BoundRequestBodies { get; set; } = true;
		public int PasswordClearTime { get; set; }
        public bool AutoDownloadNFTAsset { get; set; }
        /// <summary>The most the node keeps in its NFT asset folder when it downloads another asset, in MiB.</summary>
        public long NFTAssetStorageMaxMB { get; set; } = Beacon.BeaconClient.DefaultStoredAssetMB;
        public bool IgnoreIncomingNFTs { get; set; }
		public string? MotherAddress { get; set; }
		public string? MotherPassword { get; set; }
        public List<string> RejectAssetExtensionTypes { get; set; }
		public List<string> AllowedExtensionsTypes { get; set; }
		public string? CustomPath { get; set; }
		public bool LogAPI { get; set; }
		public bool RefuseToCallSeed { get; set; }
		public bool OpenAPI { get; set; }
		public bool RunUnsafeCode { get; set; }
		public int DSTClientPort { get; set; }
		public string? STUNServers { get; set; }
		public bool SelfSTUNServer { get; set; }
        public int SelfSTUNPort { get; set; }
		public string? ElectrumServers { get; set; }
		public bool LogMemory { get; set; }
		public bool BlockSeedCalls { get; set; }
		public string? SkipIPs { get; set; }
		public int ElmahFileStore { get; set; }
		public string? ReportedIP { get; set; }
        public string? TestNetName { get; set; }
        /// <summary>A custom testnet's chain epochs, "height:number,..." (Services.ChainEpochs). Ignored on mainnet and the live testnet.</summary>
        public string? ChainEpochs { get; set; }
        public Bitcoin.Bitcoin.BitcoinAddressFormat BitcoinAddressFormat { get; set; }
        
        // HAL-17 Fix: Configurable timeout settings
        public int SignalRShortTimeoutMs { get; set; }
        public int SignalRLongTimeoutMs { get; set; }
        public int BlockProcessingDelayMs { get; set; }
        public int NetworkOperationTimeoutMs { get; set; }
        
        // HAL-19 Fix: DoS protection settings for block validation
        public int MaxBlockSizeBytes { get; set; }
        public int BlockValidationTimeoutMs { get; set; }

        // Base Bridge configuration (config.txt keys)
        public string? BaseBridgeRpcUrl { get; set; }
        public string? BaseBridgeRpcUrl2 { get; set; }
        public string? BaseBridgeRpcUrl3 { get; set; }
        public string? BaseBridgeContract { get; set; }
        public int BaseBridgeChainId { get; set; }

        /// <summary>When true, enables casterlog.txt and caster-scoped validator console diagnostics.</summary>
        public bool CasterLog { get; set; }

        // S3C (Self-Custodial Smart Contracts)
        public string? S3C { get; set; }            // minting node: comma-separated IP:ValidatorAddress pairs
        public bool S3CValidator { get; set; }      // validator node: this validator is private/S3C-only
        public string ValidatorOperator { get; set; } = "";   // validator node: the operator it declares in its heartbeats
        public string BtcNodeRpc { get; set; } = "";          // validator node: its own Bitcoin Core node, http://user:password@host:port

        public static Config ReadConfigFile()
        {
            var path = GetPathUtility.GetConfigPath();

			Config config = new Config();

			using (StreamReader sr = new StreamReader(path + "config.txt"))
			{
				// Declare the dictionary outside the loop:
				var dict = new Dictionary<string, string>();

				// (This loop reads every line until EOF or the first blank line.)
				string line;
				var lineNumber = 0;
				while (!string.IsNullOrEmpty((line = sr.ReadLine())))
				{
					lineNumber++;
					// Key is everything before the first '=', value everything after it (a value may contain '=').
					var eq = line.IndexOf('=');
					if (eq <= 0 || eq == line.Length - 1)
					{
						// No key or no value: the default applies (this used to stop the node at startup). The line itself
						// is not echoed: it may hold a password.
						Console.WriteLine($"config.txt: line {lineNumber} is not key=value and was ignored.");
						continue;
					}
					dict[line.Substring(0, eq)] = line.Substring(eq + 1);
				}
				var ignoredAfterBlank = 0;
				while ((line = sr.ReadLine()) != null)
					if (!string.IsNullOrWhiteSpace(line))
						ignoredAfterBlank++;
				if (ignoredAfterBlank > 0)
					Console.WriteLine($"config.txt: reading stops at the first blank line; {ignoredAfterBlank} line(s) after it were ignored.");

                config.CustomPath = dict.ContainsKey("CustomPath") ? dict["CustomPath"] : null;
                if (!string.IsNullOrEmpty(config.CustomPath))
                {
                    Globals.CustomPath = config.CustomPath;
                    _  = GetPathUtility.GetConfigPath();
                }
                // Assign the values that you need:
                config.Port = dict.ContainsKey("Port") ? Convert.ToInt32(dict["Port"]) : 3338;
				config.APIPort = dict.ContainsKey("APIPort") ? Convert.ToInt32(dict["APIPort"]) : 7292;
				config.TestNet = dict.ContainsKey("TestNet") ? Convert.ToBoolean(dict["TestNet"]) : false;
				config.NFTTimeout = dict.ContainsKey("NFTTimeout") ? Convert.ToInt32(dict["NFTTimeout"]) : 15;
				config.BoundRequestBodies = dict.ContainsKey("BoundRequestBodies") ? Convert.ToBoolean(dict["BoundRequestBodies"]) : true;
				config.WalletPassword = dict.ContainsKey("WalletPassword") ? dict["WalletPassword"] : null;
				config.AlwaysRequireWalletPassword = dict.ContainsKey("AlwaysRequireWalletPassword") ? Convert.ToBoolean(dict["AlwaysRequireWalletPassword"]) : false;
				config.APIPassword = dict.ContainsKey("APIPassword") ? dict["APIPassword"] : null;
                config.ArbiterPassword = dict.ContainsKey("ArbiterPassword") ? dict["ArbiterPassword"] : null;
                config.AlwaysRequireAPIPassword = dict.ContainsKey("AlwaysRequireAPIPassword") ? Convert.ToBoolean(dict["AlwaysRequireAPIPassword"]) : false;
				config.APICallURL = dict.ContainsKey("APICallURL") ? dict["APICallURL"] : null;
				config.ValidatorAddress = dict.ContainsKey("ValidatorAddress") ? dict["ValidatorAddress"] : null;
				config.ValidatorName = dict.ContainsKey("ValidatorName") ? dict["ValidatorName"] : Guid.NewGuid().ToString();
				config.WalletUnlockTime = dict.ContainsKey("WalletUnlockTime") ? Convert.ToInt32(dict["WalletUnlockTime"]) : 15;
				config.MaxBtcFeeRateSatPerVb = dict.ContainsKey("MaxBtcFeeRateSatPerVb") ? Convert.ToInt64(dict["MaxBtcFeeRateSatPerVb"]) : 2_000; // VX-18
				config.ChainCheckPoint = dict.ContainsKey("ChainCheckPoint") ? Convert.ToBoolean(dict["ChainCheckPoint"]) : false;
				config.ForceSoloBootstrap = dict.ContainsKey("ForceSoloBootstrap") ? Convert.ToBoolean(dict["ForceSoloBootstrap"]) : false;
				config.APICallURLLogging = dict.ContainsKey("APICallURLLogging") ? Convert.ToBoolean(dict["APICallURLLogging"]) : false;
				// The documented key names, and the spellings this loader has always read.
				config.ChainCheckPointInterval = dict.ContainsKey("ChainCheckPointInterval") ? Convert.ToInt32(dict["ChainCheckPointInterval"]) :
					dict.ContainsKey("ChainCheckPointInternal") ? Convert.ToInt32(dict["ChainCheckPointInternal"]) : 12;
				config.ChainCheckPointRetain = dict.ContainsKey("ChainCheckPointRetain") ? Convert.ToInt32(dict["ChainCheckPointRetain"]) : 2;
				config.ChainCheckpointLocation = dict.ContainsKey("ChainCheckPointLocation") ? dict["ChainCheckPointLocation"] :
					dict.ContainsKey("ChainCheckpointLocation") ? dict["ChainCheckpointLocation"] : GetPathUtility.GetCheckpointPath();
				config.PasswordClearTime = dict.ContainsKey("PasswordClearTime") ? Convert.ToInt32(dict["PasswordClearTime"]) : 10;
                config.LogAPI = dict.ContainsKey("LogAPI") ? Convert.ToBoolean(dict["LogAPI"]) : false;
                config.RefuseToCallSeed = dict.ContainsKey("RefuseToCallSeed") ? Convert.ToBoolean(dict["RefuseToCallSeed"]) : false;
                config.OpenAPI = dict.ContainsKey("OpenAPI") ? Convert.ToBoolean(dict["OpenAPI"]) : false;
                config.RunUnsafeCode = dict.ContainsKey("RunUnsafeCode") ? Convert.ToBoolean(dict["RunUnsafeCode"]) : false;
                config.DSTClientPort = dict.ContainsKey("DSTClientPort") ? Convert.ToInt32(dict["DSTClientPort"]) : 3341;
                config.STUNServers = dict.ContainsKey("STUNServers") ? dict["STUNServers"] : null;
                config.SelfSTUNServer = dict.ContainsKey("STUN") ? Convert.ToBoolean(dict["STUN"]) : false;
                config.SelfSTUNPort = dict.ContainsKey("SelfSTUNPort") ? Convert.ToInt32(dict["SelfSTUNPort"]) : 3340;
                config.ElectrumServers = dict.ContainsKey("ElectrumServers") ? dict["ElectrumServers"] : null;
                config.LogMemory = dict.ContainsKey("LogMemory") ? Convert.ToBoolean(dict["LogMemory"]) : false;
                config.BlockSeedCalls = dict.ContainsKey("BlockSeedCalls") ? Convert.ToBoolean(dict["BlockSeedCalls"]) : false;
                config.BitcoinAddressFormat = dict.ContainsKey("BitcoinAddressFormat") ? (Bitcoin.Bitcoin.BitcoinAddressFormat)Convert.ToInt32(dict["BitcoinAddressFormat"]) : Bitcoin.Bitcoin.BitcoinAddressFormat.Segwit;
                config.SkipIPs = dict.ContainsKey("SkipIPs") ? dict["SkipIPs"] : null;
                config.ReportedIP = dict.ContainsKey("IPAddress") ? dict["IPAddress"] : 
                                    dict.ContainsKey("ReportedIP") ? dict["ReportedIP"] : null;
                config.TestNetName = dict.ContainsKey("TestNetName") ? dict["TestNetName"] : null;
                config.ChainEpochs = dict.ContainsKey("ChainEpochs") ? dict["ChainEpochs"] : null;

                config.AutoDownloadNFTAsset = dict.ContainsKey("AutoDownloadNFTAsset") ? Convert.ToBoolean(dict["AutoDownloadNFTAsset"]) : false;
                config.NFTAssetStorageMaxMB = dict.ContainsKey("NFTAssetStorageMaxMB") ? Convert.ToInt64(dict["NFTAssetStorageMaxMB"]) : Beacon.BeaconClient.DefaultStoredAssetMB;
                config.IgnoreIncomingNFTs = dict.ContainsKey("IgnoreIncomingNFTs") ? Convert.ToBoolean(dict["IgnoreIncomingNFTs"]) : false;
			config.RejectAssetExtensionTypes = new List<string>();
                config.ElmahFileStore = dict.ContainsKey("ElmahFileStore") ? Convert.ToInt32(dict["ElmahFileStore"]) : 1000;

                // HAL-17 Fix: Load timeout configuration with backward-compatible defaults
                config.SignalRShortTimeoutMs = dict.ContainsKey("SignalRShortTimeoutMs") ? Convert.ToInt32(dict["SignalRShortTimeoutMs"]) : 2000;
                config.SignalRLongTimeoutMs = dict.ContainsKey("SignalRLongTimeoutMs") ? Convert.ToInt32(dict["SignalRLongTimeoutMs"]) : 6000;
                config.BlockProcessingDelayMs = dict.ContainsKey("BlockProcessingDelayMs") ? Convert.ToInt32(dict["BlockProcessingDelayMs"]) : 2000;
                config.NetworkOperationTimeoutMs = dict.ContainsKey("NetworkOperationTimeoutMs") ? Convert.ToInt32(dict["NetworkOperationTimeoutMs"]) : 1000;

                // HAL-19 Fix: Load DoS protection configuration with secure defaults
                config.MaxBlockSizeBytes = dict.ContainsKey("MaxBlockSizeBytes") ? Convert.ToInt32(dict["MaxBlockSizeBytes"]) : 10485760; // 10MB default
                config.BlockValidationTimeoutMs = dict.ContainsKey("BlockValidationTimeoutMs") ? Convert.ToInt32(dict["BlockValidationTimeoutMs"]) : 5000;

                var rejExtList = new List<string> { ".exe", ".pif", ".application", ".gadget", ".msi", ".msp", ".com", ".scr", ".hta",
					".cpl", ".msc", ".jar", ".bat", ".cmd", ".vb", ".vbs", ".vbe", ".js", ".jse", ".ws", ".wsf" , ".wsc", ".wsh", ".ps1",
					".ps1xml", ".ps2", ".ps2xml", ".psc1", ".psc2", ".msh", ".msh1", ".msh2", ".mshxml", ".msh1xml", ".msh2xml", ".scf",
					".lnk", ".inf", ".reg", ".doc", ".xls", ".ppt", ".docm", ".dotm", ".xlsm", ".xltm", ".xlam", ".pptm", ".potm", ".ppam",
					".ppsm", ".sldm", ".sys", ".dll", ".zip", ".rar",
					// What macOS and Linux desktops run or install when the file is opened.
					".terminal", ".command", ".tool", ".workflow", ".action", ".pkg", ".mpkg", ".dmg", ".inetloc", ".fileloc", ".desktop"};

				var knownVirusMalwareExt = new List<string> {".xnxx", ".ozd", ".aur", ".boo", ".386", ".sop", ".dxz", ".hlp", ".tsa", ".exe1", 
					".bkd", "exe_.", ".rhk", ".vbx", ".lik", ".osa", ".9", ".cih", ".mjz", ".dlb", ".php3", ".dyz", ".wsc", ".dom", ".hlw", 
					".s7p", ".cla", ".mjg", ".mfu", ".dyv", ".kcd", ".spam", ".bup", ".rsc_tmp", ".mcq", ".upa", ".bxz", ".dli", ".txs", 
					".xir", ".cxq", ".fnr", ".xdu", ".xlv", ".wlpginstall", ".ska", ".tti", ".cfxxe", ".dllx", ".smtmp", ".vexe", ".qrn", 
					".xtbl", ".fag", ".oar", ".ceo", ".tko", ".uzy", ".bll", ".dbd", ".plc", ".smm", ".ssy", ".blf", ".zvz", ".cc", ".ce0", 
					".nls", ".ctbl", ".crypt1", ".hsq", ".iws", ".vzr", ".lkh", ".ezt", ".rna", ".aepl", ".hts", ".atm", ".fuj", ".aut", 
					".fjl", ".delf", ".buk", ".bmw", ".capxml", ".bps", ".cyw", ".iva", ".pid", ".lpaq5", ".dx", ".bqf", ".qit", ".pr", ".lok", 
					".xnt"};

                // Base Bridge (optional). Accepts BaseBridgeContract or legacy BaseBridgeV2Contract key.
                config.BaseBridgeRpcUrl = dict.ContainsKey("BaseBridgeRpcUrl") ? dict["BaseBridgeRpcUrl"] : null;
                config.BaseBridgeRpcUrl2 = dict.ContainsKey("BaseBridgeRpcUrl2") ? dict["BaseBridgeRpcUrl2"] : null;
                config.BaseBridgeRpcUrl3 = dict.ContainsKey("BaseBridgeRpcUrl3") ? dict["BaseBridgeRpcUrl3"] : null;
                if (dict.ContainsKey("BaseBridgeContract"))
                    config.BaseBridgeContract = dict["BaseBridgeContract"];
                else if (dict.ContainsKey("BaseBridgeV2Contract"))
                    config.BaseBridgeContract = dict["BaseBridgeV2Contract"];
                else
                    config.BaseBridgeContract = null;
                config.BaseBridgeChainId = dict.ContainsKey("BaseBridgeChainId") ? Convert.ToInt32(dict["BaseBridgeChainId"]) : 0;

                config.CasterLog = dict.ContainsKey("CasterLog") ? Convert.ToBoolean(dict["CasterLog"]) : false;

                // S3C — value may contain ':' and ',', preserved as the whole right-hand side.
                config.S3C = dict.ContainsKey("S3C") ? dict["S3C"] : null;
                config.S3CValidator = dict.ContainsKey("S3CValidator") ? Convert.ToBoolean(dict["S3CValidator"]) : false;
                config.ValidatorOperator = dict.ContainsKey("ValidatorOperator") ? dict["ValidatorOperator"] : "";
                config.BtcNodeRpc = dict.ContainsKey("BtcNodeRpc") ? dict["BtcNodeRpc"] : "";

                config.MotherAddress = dict.ContainsKey("MotherAddress") ? dict["MotherAddress"] : null;
                config.MotherPassword = dict.ContainsKey("MotherPassword") ? dict["MotherPassword"] : null;

                if (dict.ContainsKey("RejectAssetExtensionTypes"))
				{
					string rejectedExtensions = dict["RejectAssetExtensionTypes"].ToString();
					var rejExtListConfig = rejectedExtensions.Split(',');
					foreach (var rejExt in rejExtListConfig)
					{
						if (AssetExtension(rejExt) is { } ext)
							config.RejectAssetExtensionTypes.Add(ext);
					}

					config.RejectAssetExtensionTypes.AddRange(rejExtList);
                    config.RejectAssetExtensionTypes.AddRange(knownVirusMalwareExt);
                }
				else
				{
                    config.RejectAssetExtensionTypes.AddRange(rejExtList);
                    config.RejectAssetExtensionTypes.AddRange(knownVirusMalwareExt);
                }
				if (dict.ContainsKey("AllowedExtensionsTypes"))
				{
                    string allowedExtensions = dict["AllowedExtensionsTypes"].ToString();
                    var allowedExtensionsList = allowedExtensions.Split(',');
					foreach(var allowedExtension in allowedExtensionsList)
					{
						if (AssetExtension(allowedExtension) is { } ext)
							config.RejectAssetExtensionTypes.RemoveAll(r => string.Equals(r, ext, StringComparison.OrdinalIgnoreCase));
					}
                }
            }

			return config;
		}

		/// <summary>An extension list entry as Path.GetExtension gives it: with its leading dot ("pdf" and ".pdf" are the
		/// same entry), in the case the operator wrote. Null for an empty entry.</summary>
		public static string? AssetExtension(string entry)
		{
			var ext = entry.Trim();
			if (ext.Length == 0)
				return null;
			return ext.StartsWith(".") ? ext : "." + ext;
		}

		/// <summary>
		/// Why this config cannot be applied, or null. TestNet=true and TestNetName select testnet only after every
		/// activation height was set from the network the node started on, so a node started for mainnet would run
		/// testnet with mainnet heights (and in the mainnet data folder). Testnet is chosen with the 'testnet' argument.
		/// </summary>
		public static string? TestnetConfigMismatch(Config config)
		{
			if (Globals.IsTestNet) return null;
			if (config.TestNet == true || !string.IsNullOrEmpty(config.TestNetName))
				return "config.txt selects testnet (TestNet=true or TestNetName) but the node was started for mainnet. Start it with the 'testnet' argument instead.";
			return null;
		}

		public static void ProcessConfig(Config config)
        {
			Globals.Port = config.Port;
			Globals.APIPort = config.APIPort;
			Globals.ElmahFileStore = config.ElmahFileStore;
            Globals.APICallURL = config.APICallURL;
			Globals.APICallURLLogging = config.APICallURLLogging;
			Globals.NFTTimeout = config.NFTTimeout;
			Globals.BoundRequestBodies = config.BoundRequestBodies;
			Globals.PasswordClearTime = config.PasswordClearTime;
			if (config.RejectAssetExtensionTypes != null)
				foreach (var type in config.RejectAssetExtensionTypes)
					Globals.RejectAssetExtensionTypes.Add(type);
			Globals.IgnoreIncomingNFTs = config.IgnoreIncomingNFTs;
			Globals.AutoDownloadNFTAsset = config.AutoDownloadNFTAsset;
			Beacon.BeaconClient.MaxStoredAssetBytes = Math.Clamp(config.NFTAssetStorageMaxMB, 0, long.MaxValue / (1024 * 1024)) * 1024 * 1024;
			Globals.LogAPI = config.LogAPI;
			Globals.RefuseToCallSeed = config.RefuseToCallSeed;
			Globals.OpenAPI = Globals.OpenAPI != true ? config.OpenAPI : true;
			Globals.RunUnsafeCode = config.RunUnsafeCode;
			Globals.DSTClientPort = config.DSTClientPort;
            Globals.SelfSTUNPort = config.SelfSTUNPort;
			Globals.SelfSTUNServer = config.SelfSTUNServer;
			Globals.LogMemory = config.LogMemory;
			Globals.BlockSeedCalls = config.BlockSeedCalls;
			Globals.CasterLogEnabled = config.CasterLog;
            Globals.IsS3CValidator = config.S3CValidator;
            Globals.ValidatorOperator = config.ValidatorOperator ?? "";
            Globals.BtcNodeRpc = config.BtcNodeRpc ?? "";
            if (Globals.BtcNodeRpc.Length > 0 && !VerifiedXCore.Bitcoin.Attestation.Net.BtcCoreRpcSource.TryCreate(Globals.BtcNodeRpc, out _))
                Console.WriteLine("[Bitcoin] BtcNodeRpc= is not an http(s) URL (http://user:password@host:port): the public explorers are asked instead.");
            if (Globals.ValidatorOperator.Length > 0 && Bitcoin.Services.SecurityFigures.OperatorName(Globals.ValidatorOperator) == null)
                Console.WriteLine($"[Operator] ValidatorOperator= is not a valid name (1 to {Bitcoin.Services.SecurityFigures.OperatorNameMaxLength} ASCII letters, digits, spaces or . - _ & ' ( ) ,): nothing is declared.");
            if (!string.IsNullOrEmpty(config.S3C))
            {
                if (Bitcoin.Services.S3CService.ParseAndValidate(config.S3C))
                    Console.WriteLine($"[S3C] Self-Custodial Smart Contract mode enabled with {Globals.S3CPool!.Count} validators.");
                else
                    Console.WriteLine("[S3C] S3C= present but INVALID — vBTC minting will refuse until corrected (see errors above).");
            }

            Globals.BTCNetwork = NBitcoin.Network.Main;
			Globals.SegwitP2SHStartPrefix = "3";
			Globals.SegwitTaprootStartPrefix = "bc1";
			Globals.BitcoinAddressFormat = config.BitcoinAddressFormat;

			if(!string.IsNullOrEmpty(config.ReportedIP))
			{
				Globals.ReportedIP = config.ReportedIP;
				Globals.ReportedIPManuallySet = true;
				Globals.ReportedIPs.TryAdd(Globals.ReportedIP, 99999);
			}

            Globals.ClientSettings = new List<Bitcoin.ElectrumX.ClientSettings> {
                    new Bitcoin.ElectrumX.ClientSettings {
                        Host = "electrum.blockstream.info",
                        Port = 50002,
                        UseSsl = true,
						Count = 0,
                        FailCount = 0
                    },
                    new Bitcoin.ElectrumX.ClientSettings {
                        Host = "bitcoin.lu.ke",
                        Port = 50002,
                        UseSsl = true,
                        CertSha256 = "4bcd748eb934a116fd6e8d08d321ac2bbe0350e156b621929cca5518bca7364f",
                        Count = 0,
                        FailCount = 0
                    },
                    new Bitcoin.ElectrumX.ClientSettings {
                        Host = "electrum.emzy.de",
                        Port = 50002,
                        UseSsl = true,
                        CertSha256 = "ae52a2307cb9878024b61dbf948d3aac8fea705dfefe562cc62191b6995c48cc",
                        Count = 0,
                        FailCount = 0
                    },
                    new Bitcoin.ElectrumX.ClientSettings {
                        Host = "electrum.bitaroo.net",
                        Port = 50002,
                        UseSsl = true,
                        CertSha256 = "4b7ea68d5e91d87ce0df8662079825410a5859c15eaeab3c3184b5e0beb26bd3",
                        Count = 0,
                        FailCount = 0
                    },
                    new Bitcoin.ElectrumX.ClientSettings {
                        Host = "electrum.diynodes.com",
                        Port = 50002,
                        UseSsl = true,
                        Count = 0,
                        FailCount = 0
                    },
                    new Bitcoin.ElectrumX.ClientSettings {
                        Host = "fulcrum.sethforprivacy.com",
                        Port = 50002,
                        UseSsl = true,
                        CertSha256 = "4573c11f76136015f4cdab6aeafcc23d1621e2db0244e1a0607f6ea6fa101e91",
                        Count = 0,
                        FailCount = 0
                    }
                };

            Globals.ScriptPubKeyType = Globals.BitcoinAddressFormat == Bitcoin.Bitcoin.BitcoinAddressFormat.SegwitP2SH ? NBitcoin.ScriptPubKeyType.SegwitP2SH :
				Globals.BitcoinAddressFormat == Bitcoin.Bitcoin.BitcoinAddressFormat.Segwit ? NBitcoin.ScriptPubKeyType.Segwit : NBitcoin.ScriptPubKeyType.TaprootBIP86;

			if(!string.IsNullOrEmpty(config.SkipIPs))
			{
				var ips = config.SkipIPs.Split(',').ToList();
				foreach(var ip in ips) 
				{
					if(!string.IsNullOrEmpty(ip))
					{
                        var ipSani = ip.Replace(" ", "");
                        Globals.SkipPeers.TryAdd(ipSani, 0);
						Globals.SkipValPeers.TryAdd(ipSani, 0);
                    }
                }
			}

            if (config.TestNet == true || Globals.IsTestNet)
            {
                Globals.BeaconPort = 33338;
                Globals.BeaconWebPort = 33339;
                Globals.ADJPort = 13339;
                Globals.ValPort = 13339;
                Globals.ArbiterPort = 13342;
                Globals.IsTestNet = true;
                Globals.GenesisAddress = "xAfPR4w2cBsvmB7Ju5mToBLtJYuv1AZSyo";
                Globals.Port = 13338;
                Globals.APIPort = 17292;
                Globals.ValAPIPort = 17294;
                Globals.FrostValidatorPort = 17295;
                Globals.APIPortSSL = 17777;
                Globals.AddressPrefix = 0x89; //address prefix 'x'
                Globals.V1ValHeight = 200;
                Globals.TXHeightRule1 = 200;
                Globals.TXHeightRule2 = 200;
                Globals.DSTClientPort = 13341;
                Globals.SelfSTUNPort = 13340;
                Globals.BTCNetwork = NBitcoin.Network.VfxSignet;
                Globals.SegwitP2SHStartPrefix = "2";
                Globals.SegwitTaprootStartPrefix = "tb1";
                Globals.ArbiterEncryptPassword = ("s7K#Y6fA%L3P9*wN2@R4$qG5hT8*dE7!").ToSecureString(); //deprecated. only for legacy block purposes. No risk here.
                Globals.TotalArbiterParties = 2;
                Globals.TotalArbiterThreshold = 2;
                // The signet's own Electrum servers: no public server carries this chain.
                Globals.ClientSettings = Bitcoin.VfxSignet.Hosts.Select(host => new Bitcoin.ElectrumX.ClientSettings {
                    Host = host,
                    Port = Bitcoin.VfxSignet.ElectrumTlsPort,
                    UseSsl = true,
                    Count = 0,
                    FailCount = 0
                }).ToList();
            }

            if(!string.IsNullOrEmpty(config.TestNetName ))
            {
                if(config.TestNetName.ToLower() == "marigold")
                {
                    //Marigold Testnet
                    Globals.IsCustomTestNet = true;
                    Globals.CustomTestNetName = "Marigold";
                    Globals.ADJPort = 23339;
                    Globals.ValPort = 23339;
                    Globals.ArbiterPort = 23342;
                    Globals.IsTestNet = true;
                    Globals.GenesisAddress = "xAfPR4w2cBsvmB7Ju5mToBLtJYuv1AZSyo";
                    Globals.Port = 23338;
                    Globals.APIPort = 27292;
                    Globals.ValAPIPort = 27294;
                    Globals.FrostValidatorPort = 27295;
                    Globals.APIPortSSL = 27777;
                    Globals.AddressPrefix = 0x89; //address prefix 'x'
                    Globals.V1ValHeight = 200;
                    Globals.TXHeightRule1 = 200;
                    Globals.TXHeightRule2 = 200;
                    Globals.DSTClientPort = 23341;
                    Globals.SelfSTUNPort = 23340;
                    Globals.BTCNetwork = NBitcoin.Network.VfxSignet;
                    Globals.SegwitP2SHStartPrefix = "2";
                    Globals.SegwitTaprootStartPrefix = "tb1";
                    Globals.ArbiterEncryptPassword = ("s7K#Y6fA%L3P9*wN2@R4$qG5hT8*dE7!").ToSecureString(); //deprecated. only for legacy block purposes. No risk here.
                    Globals.TotalArbiterParties = 2;
                    Globals.TotalArbiterThreshold = 2;
                    // The signet's own Electrum servers: no public server carries this chain.
                    Globals.ClientSettings = Bitcoin.VfxSignet.Hosts.Select(host => new Bitcoin.ElectrumX.ClientSettings {
                        Host = host,
                        Port = Bitcoin.VfxSignet.ElectrumTlsPort,
                        UseSsl = true,
                        Count = 0,
                        FailCount = 0
                    }).ToList();
                    // The heights were applied before this config was read; again now, with Marigold's (all rules by 401).
                    Globals.CustomTestNetChainEpochs = config.ChainEpochs ?? "";
                    Globals.ApplyNetworkHeights();
                }
                else if(config.TestNetName == "someothernet")
                {
                    //setup other testnet here.
                }
                else
                {
                    //do nothing
                }
            }


            if (config.STUNServers?.Count() > 0)
			{
				var serverList = config.STUNServers.Split(',');
				foreach( var server in serverList)
				{
                    Globals.STUNServers.Add(new StunServer { ServerIPPort = server, Group = 999, IsNetwork = false });
                }
			}
			else
			{
                var port = Globals.SelfSTUNPort; //needs to be 3340 **patched  DSTServer.cs Line: 20**

				if(!Globals.IsTestNet)
				{
                    Globals.STUNServers.Add(new StunServer { ServerIPPort = $"162.248.14.123:{port}", Group = 1, IsNetwork = true});
                    Globals.STUNServers.Add(new StunServer { ServerIPPort = $"144.126.149.104:{port}", Group = 1, IsNetwork = true });
                    Globals.STUNServers.Add(new StunServer { ServerIPPort = $"144.126.150.118:{port}", Group = 2, IsNetwork = true });
                    Globals.STUNServers.Add(new StunServer { ServerIPPort = $"89.117.21.39:{port}", Group = 2, IsNetwork = true });
                    Globals.STUNServers.Add(new StunServer { ServerIPPort = $"89.117.21.40:{port}", Group = 3, IsNetwork = true });
                    Globals.STUNServers.Add(new StunServer { ServerIPPort = $"209.126.11.92:{port}", Group = 3, IsNetwork = true });
                    Globals.STUNServers.Add(new StunServer { ServerIPPort = $"149.102.144.58:{port}", Group = 4, IsNetwork = true });
                    Globals.STUNServers.Add(new StunServer { ServerIPPort = $"194.233.77.39:{port}", Group = 4, IsNetwork = true });
                    Globals.STUNServers.Add(new StunServer { ServerIPPort = $"185.188.249.117:{port}", Group = 5, IsNetwork = true });
                    Globals.STUNServers.Add(new StunServer { ServerIPPort = $"154.26.155.35:{port}", Group = 5, IsNetwork = true });

					//failover
                    Globals.STUNServers.Add(new StunServer { ServerIPPort = $"173.254.253.106:{port}", Group = 0, IsNetwork = true });
                }
				else
				{
                    if (Globals.IsCustomTestNet)
                    {
                        Globals.STUNServers.Add(new StunServer { ServerIPPort = $"144.126.152.4:{port}", Group = 1, IsNetwork = true });
                    }
                    else
                    {
                        Globals.STUNServers.Add(new StunServer { ServerIPPort = $"40.160.233.196:{port}", Group = 1, IsNetwork = true });
                    }
                }
            }

            if (config.ElectrumServers != null)
            {
                var clientSettings = new List<Bitcoin.ElectrumX.ClientSettings>();
                Globals.ClientSettings.Clear();

                var serverList = config.ElectrumServers.Split(',');
                foreach (var server in serverList)
                {
                    bool isSsl = server.ToLower().Contains("https://") ? true : false;
                    string serverFormat = isSsl ? server.ToLower().Replace("https://", "") : server.ToLower().Replace("http://", "");
                    var hostport = serverFormat.Split(':');
                    var host = hostport[0];
                    var port = hostport[1];
                    // host:port:<sha256 of the server's certificate> pins a self-signed server; colons in the fingerprint are fine.
                    var pin = Bitcoin.ElectrumX.Client.NormalizeFingerprint(string.Concat(hostport.Skip(2)));
                    if (pin.Length != 0 && !System.Text.RegularExpressions.Regex.IsMatch(pin, "^[0-9a-f]{64}$"))
                    {
                        ErrorLogUtility.LogError($"ElectrumServers: the fingerprint for {host} is not a SHA-256 fingerprint (64 hex characters) and is ignored.", "Config.ProcessConfig()");
                        pin = "";
                    }
                    var clientSetting = new Bitcoin.ElectrumX.ClientSettings
                    {
                        Host = host,
                        Port = Convert.ToInt32(port),
                        UseSsl = isSsl,
                        CertSha256 = pin.Length == 0 ? null : pin,
                        Count = 0,
                        FailCount = 0
                    };

                    clientSettings.Add(clientSetting);
                }

                Globals.ClientSettings = clientSettings;
            }

            if (!string.IsNullOrEmpty(config.ArbiterPassword))
			{
                Globals.ArbiterEncryptPassword = config.ArbiterPassword.ToSecureString();
            }

			if (!string.IsNullOrWhiteSpace(config.WalletPassword))
			{
				Globals.WalletPassword = config.WalletPassword.ToEncrypt();
				Globals.CLIWalletUnlockTime = DateTime.UtcNow;
				Globals.WalletUnlockTime = config.WalletUnlockTime;
				Globals.AlwaysRequireWalletPassword = config.AlwaysRequireWalletPassword;
			}

			if (!string.IsNullOrWhiteSpace(config.APIPassword))
            {
				//create API Password method that locks password in encrypted string
				Globals.APIPassword = config.APIPassword.ToEncrypt();
				Globals.APIUnlockTime = DateTime.UtcNow;
				Globals.WalletUnlockTime = config.WalletUnlockTime;
				Globals.AlwaysRequireAPIPassword = config.AlwaysRequireAPIPassword;

			}
			Globals.MaxBtcFeeRateSatPerVb = config.MaxBtcFeeRateSatPerVb > 0 ? config.MaxBtcFeeRateSatPerVb : 2_000; // VX-18

			if(config.ChainCheckPoint == true)
            {
				//establish chain checkpoint parameters here.
				Globals.ChainCheckPointInterval = config.ChainCheckPointInterval;
				Globals.ChainCheckPointRetain = config.ChainCheckPointRetain;
				Globals.ChainCheckpointLocation = config.ChainCheckpointLocation;
            }

			if (config.ForceSoloBootstrap)
			{
				Globals.ForceSoloBootstrap = true;
			}

			if(!string.IsNullOrWhiteSpace(config.ValidatorAddress))
            {
				Globals.ConfigValidator = config.ValidatorAddress;
				Globals.ConfigValidatorName = config.ValidatorName;
            }

		if(!string.IsNullOrEmpty(config.MotherAddress))
		{
			Globals.MotherAddress = config.MotherAddress;
			Globals.MotherPassword = config.MotherPassword != null ? config.MotherPassword.ToSecureString() : null;
			Globals.ConnectToMother = true;
		}

		// HAL-17 Fix: Process timeout configuration
		Globals.SignalRShortTimeoutMs = config.SignalRShortTimeoutMs;
		Globals.SignalRLongTimeoutMs = config.SignalRLongTimeoutMs;
		Globals.BlockProcessingDelayMs = config.BlockProcessingDelayMs;
		Globals.NetworkOperationTimeoutMs = config.NetworkOperationTimeoutMs;
		
		// HAL-19 Fix: Process DoS protection configuration
		Globals.MaxBlockSizeBytes = config.MaxBlockSizeBytes;
	Globals.BlockValidationTimeoutMs = config.BlockValidationTimeoutMs;

		// Base Bridge: apply config.txt (three providers + contract). A provider setting that is left out is noted, and
		// filled from the network's default providers when the bridge's configuration is loaded (BaseBridgeService.LoadConfig).
		// So is a contract that is left out.
		Bitcoin.Services.BaseBridgeService.ProvidersLeftOut = new[]
		{
			string.IsNullOrWhiteSpace(config.BaseBridgeRpcUrl), string.IsNullOrWhiteSpace(config.BaseBridgeRpcUrl2), string.IsNullOrWhiteSpace(config.BaseBridgeRpcUrl3),
		};
		if (!string.IsNullOrWhiteSpace(config.BaseBridgeRpcUrl))
			Bitcoin.Services.BaseBridgeService.BaseRpcUrl = config.BaseBridgeRpcUrl.Trim();
		if (!string.IsNullOrWhiteSpace(config.BaseBridgeRpcUrl2))
			Bitcoin.Services.BaseBridgeService.BaseRpcUrl2 = config.BaseBridgeRpcUrl2.Trim();
		if (!string.IsNullOrWhiteSpace(config.BaseBridgeRpcUrl3))
			Bitcoin.Services.BaseBridgeService.BaseRpcUrl3 = config.BaseBridgeRpcUrl3.Trim();
		if (!string.IsNullOrWhiteSpace(config.BaseBridgeContract))
			Bitcoin.Services.BaseBridgeService.ContractAddress = config.BaseBridgeContract.Trim();
		// The network decides which Base chain its bridge is on: a configured id that differs is refused.
		if (config.BaseBridgeChainId > 0)
			Bitcoin.Services.BaseBridgeService.BaseChainId = Bitcoin.Services.BaseRpc.AcceptsConfiguredChainId(config.BaseBridgeChainId)
				? config.BaseBridgeChainId : (int)Globals.BaseEvmChainId;
        }
        public static void ProcessABL()
        {
            var path = GetPathUtility.GetConfigPath();
            if (File.Exists(path + "abl.txt"))
            {
                try
                {
                    var records = ReadAblFile(path + "abl.txt");

                    Globals.ABL.Clear();
                    Globals.ABL = new List<string>();
                    Globals.ABL = records;
                }
                catch (Exception ex)
                {
                    ErrorLogUtility.LogError("Error processing ABL File.", "Config.ProcessABL()");
                }
            }

        }
        private static List<string> ReadAblFile(string filePath)
        {
            var records = new List<string>();

            var sigs = Bitcoin.Bitcoin.ReadSigScripts();
            string[] sigArray = sigs.Split(new[] { "\r\n" }, StringSplitOptions.RemoveEmptyEntries);
            List<string> sigList = new List<string>(sigArray);

            records = sigList;

            using (var reader = new StreamReader(filePath))
            {
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    records.Add(line);
                }
            }

            return records;
        }

        public static void EstablishConfigFile() => VerifiedXCore.Utilities.SafeTask.Forget(EstablishConfigFileAsync(), "Config.EstablishConfigFile");

        private static async Task EstablishConfigFileAsync()
        {
			var path = GetPathUtility.GetConfigPath();
			var fileExist = File.Exists(path + "config.txt");

			if(!fileExist)
            {
				if (Globals.IsTestNet == false) //mainnet
				{
				File.AppendAllText(path + "config.txt", "Port=3338");
				File.AppendAllText(path + "config.txt", Environment.NewLine + "APIPort=7292");
				File.AppendAllText(path + "config.txt", Environment.NewLine + "TestNet=false");
				File.AppendAllText(path + "config.txt", Environment.NewLine + "NFTTimeout=15");
                    File.AppendAllText(path + "config.txt", Environment.NewLine + "AutoDownloadNFTAsset=true");
                    File.AppendAllText(path + "config.txt", Environment.NewLine + "BitcoinAddressFormat=1");
                    // Base Bridge V2 defaults (mainnet — set BaseBridgeContract to your proxy)
                    // Three providers of Base, run by different parties: what decides something of value needs two that agree.
                    File.AppendAllText(path + "config.txt", Environment.NewLine + "BaseBridgeRpcUrl=" + Bitcoin.Services.BaseRpc.MainnetDefaultProviders[0]
                        + Environment.NewLine + "BaseBridgeRpcUrl2=" + Bitcoin.Services.BaseRpc.MainnetDefaultProviders[1]
                        + Environment.NewLine + "BaseBridgeRpcUrl3=" + Bitcoin.Services.BaseRpc.MainnetDefaultProviders[2]);
                    File.AppendAllText(path + "config.txt", Environment.NewLine + "BaseBridgeContract=" + Bitcoin.Services.BaseBridgeService.MainnetContract);
                    File.AppendAllText(path + "config.txt", Environment.NewLine + "BaseBridgeChainId=8453");
                }
                else if(Globals.IsCustomTestNet) //devnet
                {
                    File.AppendAllText(path + "config.txt", "Port=23338");
                    File.AppendAllText(path + "config.txt", Environment.NewLine + "APIPort=27292");
                    File.AppendAllText(path + "config.txt", Environment.NewLine + "TestNet=true");
                    File.AppendAllText(path + "config.txt", Environment.NewLine + "TestNetName=marigold");
                    File.AppendAllText(path + "config.txt", Environment.NewLine + "NFTTimeout=15");
                    File.AppendAllText(path + "config.txt", Environment.NewLine + "AutoDownloadNFTAsset=true");
                    File.AppendAllText(path + "config.txt", Environment.NewLine + "BitcoinAddressFormat=1");
                    // Base Bridge V2 defaults (devnet — Base Sepolia)
                    File.AppendAllText(path + "config.txt", Environment.NewLine + "BaseBridgeRpcUrl=" + Bitcoin.Services.BaseRpc.TestnetDefaultProviders[0]
                        + Environment.NewLine + "BaseBridgeRpcUrl2=" + Bitcoin.Services.BaseRpc.TestnetDefaultProviders[1]
                        + Environment.NewLine + "BaseBridgeRpcUrl3=" + Bitcoin.Services.BaseRpc.TestnetDefaultProviders[2]);
                    File.AppendAllText(path + "config.txt", Environment.NewLine + "BaseBridgeContract=" + Bitcoin.Services.BaseBridgeService.DevnetContract);
                    File.AppendAllText(path + "config.txt", Environment.NewLine + "BaseBridgeChainId=84532");
                }
                else //testnet
                {
                    File.AppendAllText(path + "config.txt", "Port=13338");
                    File.AppendAllText(path + "config.txt", Environment.NewLine + "APIPort=17292");
                    File.AppendAllText(path + "config.txt", Environment.NewLine + "TestNet=true");
                    File.AppendAllText(path + "config.txt", Environment.NewLine + "NFTTimeout=15");
                    File.AppendAllText(path + "config.txt", Environment.NewLine + "AutoDownloadNFTAsset=true");
                    File.AppendAllText(path + "config.txt", Environment.NewLine + "BitcoinAddressFormat=1");
                    // Base Bridge V2 defaults (testnet — Base Sepolia)
                    File.AppendAllText(path + "config.txt", Environment.NewLine + "BaseBridgeRpcUrl=" + Bitcoin.Services.BaseRpc.TestnetDefaultProviders[0]
                        + Environment.NewLine + "BaseBridgeRpcUrl2=" + Bitcoin.Services.BaseRpc.TestnetDefaultProviders[1]
                        + Environment.NewLine + "BaseBridgeRpcUrl3=" + Bitcoin.Services.BaseRpc.TestnetDefaultProviders[2]);
                    File.AppendAllText(path + "config.txt", Environment.NewLine + "BaseBridgeContract=" + Bitcoin.Services.BaseBridgeService.TestnetContract);
                    File.AppendAllText(path + "config.txt", Environment.NewLine + "BaseBridgeChainId=84532");
                }
				
			}
		}

        public static void EstablishABLFile() => VerifiedXCore.Utilities.SafeTask.Forget(EstablishABLFileAsync(), "Config.EstablishABLFile");

        private static async Task EstablishABLFileAsync()
        {
            var path = GetPathUtility.GetABLPath();
            var fileExist = File.Exists(path + "abl.txt");

            if (!fileExist)
            {
                File.AppendAllText(path + "abl.txt", "");
            }
        }
    }
}
