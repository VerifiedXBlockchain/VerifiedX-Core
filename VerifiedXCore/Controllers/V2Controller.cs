using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using NBitcoin;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Models.SmartContracts;
using System.Security.Principal;

namespace VerifiedXCore.Controllers
{
    [ActionFilterController]
    [Route("api/[controller]")]
    [Route("api/[controller]/{somePassword?}")]
    [ApiController]
    public class V2Controller : ControllerBase
    {
        /// <summary>
        /// Check Status of API
        /// </summary>
        /// <returns></returns>
        [HttpGet]
        public IEnumerable<string> Get()
        {
            return new string[] { "VFX-Wallet", "API V2" };
        }

        /// <summary>
        /// Gets VFX and Token Balances
        /// </summary>
        /// <returns></returns>
        [HttpGet]
        [Route("GetBalances")]
        public async Task<string> GetBalances()
        {
            var output = "Command not recognized."; // this will only display if command not recognized.
            var accounts = AccountData.GetAccounts();
            var rAccounts = ReserveAccount.GetReserveAccounts();

            // Read one copy at a time, keeping its id and only what a token's balance shows (its name, ticker and decimals).
            var scs = SmartContractMain.SmartContractData.GetSCs().FindAll()
                    .Where(x => x.Features != null &&
                        !x.Features.Where(y => y != null && (y.FeatureName == FeatureName.Tokenization || y.FeatureName == FeatureName.TokenizationV2)).Any())
                    .Select(x => new SmartContractMain
                    {
                        SmartContractUID = x.SmartContractUID,
                        Features = x.Features.Where(f => f != null && f.FeatureName == FeatureName.Token).Select(f => new SmartContractFeatures
                        {
                            FeatureName = f.FeatureName,
                            FeatureFeatures = f.FeatureFeatures is TokenFeature t
                                ? new TokenFeature { TokenName = t.TokenName, TokenTicker = t.TokenTicker, TokenDecimalPlaces = t.TokenDecimalPlaces }
                                : f.FeatureFeatures,
                        }).ToList(),
                    })
                    .ToList();

            if (accounts.Count() == 0)
            {
                return JsonConvert.SerializeObject(new { Success = false, Message = $"No Accounts Found" });
            }
            else
            {
                var accountList = accounts.Query().Where(x => true).ToEnumerable();
                List<AccountBalance> accountBalanceList = new List<AccountBalance>();
                foreach (var account in accountList)
                {
                    List<TokenAccount> tokenAccounts = new List<TokenAccount>();
                    var stateAccount = StateData.GetSpecificAccountStateTrei(account.Address);
                    if (stateAccount != null)
                    {
                        AccountBalance accountBalance = new AccountBalance
                        {
                            Address = account.Address,
                            RBXBalance = account.Balance,
                            RBXLockedBalance = account.LockedBalance,
                            TokenAccounts = stateAccount.TokenAccounts?.Count > 0 ? stateAccount.TokenAccounts : tokenAccounts
                        };
                        accountBalanceList.Add(accountBalance);
                    }
                    else
                    {
                        AccountBalance accountBalance = new AccountBalance
                        {
                            Address = account.Address,
                            RBXBalance = 0.0M,
                            RBXLockedBalance = 0.0M,
                            TokenAccounts = tokenAccounts
                        };
                        accountBalanceList.Add(accountBalance);
                    }
                }

                if(rAccounts?.Count > 0)
                {
                    foreach(var rAccount in rAccounts)
                    {
                        List<TokenAccount> tokenAccounts = new List<TokenAccount>();
                        var stateAccount = StateData.GetSpecificAccountStateTrei(rAccount.Address);
                        if (stateAccount != null)
                        {
                            AccountBalance accountBalance = new AccountBalance
                            {
                                Address = rAccount.Address,
                                RBXBalance = rAccount.AvailableBalance,
                                TokenAccounts = stateAccount.TokenAccounts?.Count > 0 ? stateAccount.TokenAccounts : tokenAccounts
                            };
                            accountBalanceList.Add(accountBalance);
                        }
                        else
                        {
                            AccountBalance accountBalance = new AccountBalance
                            {
                                Address = rAccount.Address,
                                RBXBalance = 0.0M,
                                RBXLockedBalance = 0.0M,
                                TokenAccounts = tokenAccounts
                            };
                            accountBalanceList.Add(accountBalance);
                        }
                    }
                }

                if(scs.Any())
                {
                    var tokenList = accountBalanceList.Select(x => x.TokenAccounts).FirstOrDefault();
                    if (tokenList != null)
                    {
                        var scStateTrei = SmartContractStateTrei.GetSCST();
                        if (scStateTrei != null)
                        {
                            foreach (var sc in scs)
                            {
                                try
                                {
                                    if (sc != null)
                                    {
                                        var sToken = tokenList.Where(x => x.SmartContractUID == sc.SmartContractUID).FirstOrDefault();
                                        if (sToken == null)
                                        {
                                            var scState = scStateTrei.FindOne(x => x.SmartContractUID == sc.SmartContractUID);
                                            if (scState != null)
                                            {
                                                var sAccount = accounts.FindOne(x => x.Address == scState.OwnerAddress);
                                                if (sAccount != null)
                                                {
                                                    TokenAccount tknAcc = null;
                                                    var scFeature = sc.Features.Where(x => x.FeatureName == FeatureName.Token).FirstOrDefault();
                                                    if (scFeature != null)
                                                    {
                                                        var scTokenFeature = (TokenFeature)scFeature.FeatureFeatures;
                                                        tknAcc = new TokenAccount
                                                        {
                                                            Balance = 0.0M,
                                                            DecimalPlaces = scTokenFeature.TokenDecimalPlaces,
                                                            LockedBalance = 0.0M,
                                                            SmartContractUID = sc.SmartContractUID,
                                                            TokenName = scTokenFeature.TokenName,
                                                            TokenTicker = scTokenFeature.TokenTicker
                                                        };
                                                    }
                                                    else
                                                    {
                                                        var scV2Feature = sc.Features.Where(x => x.FeatureName == FeatureName.TokenizationV2).FirstOrDefault();
                                                        if (scV2Feature != null)
                                                        {
                                                            var tv2 = scV2Feature.FeatureFeatures is TokenizationV2Feature tv2Direct
                                                                ? tv2Direct
                                                                : JsonConvert.DeserializeObject<TokenizationV2Feature>(scV2Feature.FeatureFeatures.ToString());
                                                            if (tv2 != null)
                                                            {
                                                                tknAcc = new TokenAccount
                                                                {
                                                                    Balance = 0.0M,
                                                                    DecimalPlaces = 8,
                                                                    LockedBalance = 0.0M,
                                                                    SmartContractUID = sc.SmartContractUID,
                                                                    TokenName = tv2.AssetName,
                                                                    TokenTicker = tv2.AssetTicker
                                                                };
                                                            }
                                                        }
                                                    }

                                                    if (tknAcc != null)
                                                    {
                                                        var nAccBalList = accountBalanceList.Where(x => x.Address == scState.OwnerAddress).FirstOrDefault();
                                                        if (nAccBalList != null)
                                                        {
                                                            if(!nAccBalList.TokenAccounts.Exists(x => x.SmartContractUID == tknAcc.SmartContractUID))
                                                                nAccBalList.TokenAccounts.Add(tknAcc);
                                                        }
                                                    }
                                                }
                                                else
                                                {
                                                    var rAccount = ReserveAccount.GetReserveAccountSingle(scState.OwnerAddress);
                                                    if (rAccount != null)
                                                    {
                                                        TokenAccount tknAcc = null;
                                                        var scFeature = sc.Features.Where(x => x.FeatureName == FeatureName.Token).FirstOrDefault();
                                                        if (scFeature != null)
                                                        {
                                                            var scTokenFeature = (TokenFeature)scFeature.FeatureFeatures;
                                                            tknAcc = new TokenAccount
                                                            {
                                                                Balance = 0.0M,
                                                                DecimalPlaces = scTokenFeature.TokenDecimalPlaces,
                                                                LockedBalance = 0.0M,
                                                                SmartContractUID = sc.SmartContractUID,
                                                                TokenName = scTokenFeature.TokenName,
                                                                TokenTicker = scTokenFeature.TokenTicker
                                                            };
                                                        }
                                                        else
                                                        {
                                                            var scV2Feature = sc.Features.Where(x => x.FeatureName == FeatureName.TokenizationV2).FirstOrDefault();
                                                            if (scV2Feature != null)
                                                            {
                                                                var tv2 = scV2Feature.FeatureFeatures is TokenizationV2Feature tv2Direct
                                                                    ? tv2Direct
                                                                    : JsonConvert.DeserializeObject<TokenizationV2Feature>(scV2Feature.FeatureFeatures.ToString());
                                                                if (tv2 != null)
                                                                {
                                                                    tknAcc = new TokenAccount
                                                                    {
                                                                        Balance = 0.0M,
                                                                        DecimalPlaces = 8,
                                                                        LockedBalance = 0.0M,
                                                                        SmartContractUID = sc.SmartContractUID,
                                                                        TokenName = tv2.AssetName,
                                                                        TokenTicker = tv2.AssetTicker
                                                                    };
                                                                }
                                                            }
                                                        }

                                                        if (tknAcc != null)
                                                        {
                                                            var nAccBalList = accountBalanceList.Where(x => x.Address == scState.OwnerAddress).FirstOrDefault();
                                                            if (nAccBalList != null)
                                                            {
                                                                if (!nAccBalList.TokenAccounts.Exists(x => x.SmartContractUID == tknAcc.SmartContractUID))
                                                                    nAccBalList.TokenAccounts.Add(tknAcc);
                                                            }
                                                        }
                                                    }
                                                }

                                            }
                                        }

                                    }
                                }
                                catch (Exception ex)
                                {

                                }
                            }
                        }
                    }
                }

                return JsonConvert.SerializeObject(new { Success = true, Message = $"Accounts Found", AccountBalances = accountBalanceList });
            }
        }

        /// <summary>
        /// Gets VFX and Token Balances from State for specific address. Local or Remote
        /// </summary>
        /// <param name="address"></param>
        /// <returns></returns>
        [HttpGet]
        [Route("GetStateBalance/{address}")]
        public async Task<string> GetStateBalance(string address)
        {
            var stateAccount = StateData.GetSpecificAccountStateTrei(address);
            List<TokenAccount> tokenAccounts = new List<TokenAccount>();

            if (stateAccount == null)
                return JsonConvert.SerializeObject(new { Success = false, Message = $"Account not found." });

            AccountBalance accountBalance = new AccountBalance
            {
                Address = stateAccount.Key,
                RBXBalance = stateAccount.Balance,
                RBXLockedBalance= stateAccount.LockedBalance,
                TokenAccounts = stateAccount.TokenAccounts?.Count > 0 ? stateAccount.TokenAccounts : tokenAccounts
            };

            return JsonConvert.SerializeObject(new { Success = true, Message = $"Account Found", AccountBalance = accountBalance });

        }

        /// <summary>
        /// Get Adnr from Address
        /// </summary>
        /// <param name="adnr"></param>
        /// <returns></returns>
        [HttpGet]
        [Route("ResolveAdnr/{**adnr}")]
        public async Task<string> ResolveAdnr(string adnr)
        {
            if(!string.IsNullOrEmpty(adnr))
            {
                if (adnr.ToLower().Contains(".vfx") || adnr.ToLower().Contains(".rbx"))
                {
                    var rbxAdnr = Adnr.GetAddress(adnr.ToLower());
                    if(rbxAdnr.Item1)
                    {
                        return JsonConvert.SerializeObject(new { Success = true, Message = $"ADNR Resolved", Address = rbxAdnr.Item2 });
                    }
                    else
                    {
                        return JsonConvert.SerializeObject(new { Success = false, Message = $"ADNR Could not be resolved for VFX" });
                    }
                }

                if(adnr.ToLower().Contains(".btc"))
                {
                    var btcAdnr = BitcoinAdnr.GetAddress(adnr.ToLower());
                    if (btcAdnr.Item1)
                    {
                        return JsonConvert.SerializeObject(new { Success = true, Message = $"ADNR Resolved", Address = btcAdnr.Item2 });
                    }
                    else
                    {
                        return JsonConvert.SerializeObject(new { Success = false, Message = $"ADNR Could not be resolved for BTC" });
                    }
                }
            }
            
            return JsonConvert.SerializeObject(new { Success = false, Message = $"ADNR Could not be resolved." });
        }

        /// <summary>
        /// Get adnr from address
        /// </summary>
        /// <param name="address"></param>
        /// <param name="asset"></param>
        /// <returns></returns>
        [HttpGet]
        [Route("ResolveAddressAdnr/{address}/{asset}")]
        public async Task<string> ResolveAddressAdnr(string address, string asset)
        {
            if (!string.IsNullOrEmpty(address) && !string.IsNullOrEmpty(asset))
            {
                if (asset.ToLower() == "rbx")
                {
                    var rbxAdnr = Adnr.GetAdnr(address);
                    if (!string.IsNullOrEmpty(rbxAdnr))
                    {
                        return JsonConvert.SerializeObject(new { Success = true, Message = $"Address Resolved", Adnr = rbxAdnr });
                    }
                    else
                    {
                        return JsonConvert.SerializeObject(new { Success = false, Message = $"Address Could not be resolved for VFX" });
                    }
                }

                if (asset.ToLower() == "btc")
                {
                    var btcAdnr = BitcoinAdnr.GetAdnr(address);
                    if (!string.IsNullOrEmpty(btcAdnr))
                    {
                        return JsonConvert.SerializeObject(new { Success = true, Message = $"Address Resolved", Adnr = btcAdnr });
                    }
                    else
                    {
                        return JsonConvert.SerializeObject(new { Success = false, Message = $"Address Could not be resolved for BTC" });
                    }
                }
            }

            return JsonConvert.SerializeObject(new { Success = false, Message = $"Address Could not be resolved." });
        }

        /// <summary>
        /// Get Validator Winning Proofs
        /// </summary>
        /// <returns></returns>
        [HttpGet]
        [Route("GetWinningProofs")]
        public async Task<string> GetWinningProofs()
        {
            if(Globals.WinningProofs.Any())
                return JsonConvert.SerializeObject(new { Success = true, Message = $"Proofs Found", WinningProofs = Globals.WinningProofs }, Formatting.Indented);

            return JsonConvert.SerializeObject(new { Success = true, Message = $"No Proofs found" });
        }

        /// <summary>
        /// Get Validator Pool
        /// </summary>
        /// <returns></returns>
        [HttpGet]
        [Route("ValidatorPool")]
        public async Task<string> ValidatorPool()
        {
            if (Globals.NetworkValidators.Any())
                return JsonConvert.SerializeObject(new { Success = true, Message = $"Validators Found", NetworkValidators = Globals.NetworkValidators }, Formatting.Indented);

            return JsonConvert.SerializeObject(new { Success = false, Message = $"No Validators found" });
        }

        /// <summary>
        /// Get ConsensusHeaderQueue Pool
        /// </summary>
        /// <returns></returns>
        [HttpGet]
        [Route("ConsensusHeaderQueue")]
        public async Task<string> ConsensusHeaderQueue()
        {
            if (Globals.ConsensusHeaderQueue.Any())
                return JsonConvert.SerializeObject(new { Success = true, Message = $"Consensus Queue Found", ConsensusHeaderQueue = Globals.ConsensusHeaderQueue }, Formatting.Indented);

            return JsonConvert.SerializeObject(new { Success = false, Message = $"No Consensus Queue found" });
        }

        /// <summary>
        /// Get ProducerDict Pool
        /// </summary>
        /// <returns></returns>
        [HttpGet]
        [Route("Producers")]
        public async Task<string> Producers()
        {
            if (Globals.ProducerDict.Any())
                return JsonConvert.SerializeObject(new { Success = true, Message = $"Producers Found", ProducerDict = Globals.ProducerDict }, Formatting.Indented);

            return JsonConvert.SerializeObject(new { Success = false, Message = $"No Producers found" });
        }

        /// <summary>
        /// Get FailedProducerDict Pool
        /// </summary>
        /// <returns></returns>
        [HttpGet]
        [Route("FailedProducers")]
        public async Task<string> FailedProducers()
        {
            if (Globals.FailedProducerDict.Any())
                return JsonConvert.SerializeObject(new { Success = true, Message = $"Failed Producers Found", FailedProducerDict = Globals.FailedProducerDict }, Formatting.Indented);

            return JsonConvert.SerializeObject(new { Success = false, Message = $"No Failed Producers found" });
        }

        /// <summary>
        /// Get FailedProducers Pool
        /// </summary>
        /// <returns></returns>
        [HttpGet]
        [Route("BannedFailedProducers")]
        public async Task<string> BannedFailedProducers()
        {
            if (Globals.FailedProducers.Any())
                return JsonConvert.SerializeObject(new { Success = true, Message = $"Failed Producers Found", FailedProducers = Globals.FailedProducers }, Formatting.Indented);

            return JsonConvert.SerializeObject(new { Success = false, Message = $"No Failed Producers found" });
        }

        /// <summary>
        /// Get Validator Backup Proofs
        /// </summary>
        /// <returns></returns>
        [HttpGet]
        [Route("GetBackupProofs")]
        public async Task<string> GetBackupProofs()
        {
            if (Globals.BackupProofs.Any())
                return JsonConvert.SerializeObject(new { Success = true, Message = $"Proofs Found", BackupProofs = Globals.BackupProofs }, Formatting.Indented);

            return JsonConvert.SerializeObject(new { Success = true, Message = $"No Proofs found" });
        }

        /// <summary>
        /// Get Validator Winning Proofs
        /// </summary>
        /// <returns></returns>
        [HttpGet]
        [Route("GetFinalizedProofs")]
        public async Task<string> GetFinalizedProofs()
        {
            if (Globals.FinalizedWinner.Any())
                return JsonConvert.SerializeObject(new { Success = true, Message = $"Finalized Proofs Found", FinalizedProofs = Globals.FinalizedWinner }, Formatting.Indented);

            return JsonConvert.SerializeObject(new { Success = true, Message = $"No Finalized Proofs found" });
        }

        /// <summary>
        /// Get Next Validator BLock
        /// </summary>
        /// <returns></returns>
        [HttpGet]
        [Route("GetNextValBlock")]
        public async Task<string> GetNextValBlock()
        {
            return JsonConvert.SerializeObject(new { Success = true, Message = $"Block Found", Globals.NextValidatorBlock }, Formatting.Indented);
        }

        /// <summary>
        /// Get Network Block Queue
        /// </summary>
        /// <returns></returns>
        [HttpGet]
        [Route("GetNetworkBlockQueue")]
        public async Task<string> GetNetworkBlockQueue()
        {
            if (Globals.NetworkBlockQueue.Any())
                return JsonConvert.SerializeObject(new { Success = true, Message = $"Blocks Found", FinalizedProofs = Globals.NetworkBlockQueue }, Formatting.Indented);

            return JsonConvert.SerializeObject(new { Success = true, Message = $"No Blocks found" });
        }

        /// <summary>
        /// Get Val List
        /// </summary>
        /// <returns></returns>
        [HttpGet]
        [Route("GetValLists")]
        public async Task<string> GetValLists()
        {
            var networkVals = Globals.NetworkValidators.Values.ToList();
            var valVals = Globals.ValidatorNodes.Values.ToList();

            return JsonConvert.SerializeObject(new { Success = true, Message = $"", NetworkVals = networkVals, ValidatorNodes = valVals }, Formatting.Indented);
        }

        /// <summary>
        /// Get caster round List
        /// </summary>
        /// <returns></returns>
        [HttpGet]
        [Route("GetCasterRounds")]
        public async Task<string> GetCasterRounds()
        {
            var rounds = Globals.CasterRoundDict.Values.ToList();

            return JsonConvert.SerializeObject(new { Success = true, Message = $"", CasterRounds = rounds }, Formatting.Indented);
        }


        /// <summary>VX-22: request body limit for the image decompression routes (Kestrel's default was 30 MB).</summary>
        public const int MaxCompressedImageRequestBytes = 4_000_000;
        /// <summary>VX-22: absolute output bound for a decompressed image.</summary>
        public const int MaxDecompressedImageBytes = 16 * 1024 * 1024;
        /// <summary>VX-22: images are already compressed, so a real one expands ~1:1; the audit's payload expanded 771:1.</summary>
        public const int MaxImageExpansionRatio = 100;

        /// <summary>
        /// VX-22: decompresses a caller-supplied image within the absolute bound and the expansion-ratio bound (small
        /// inputs may expand to 64 KB regardless of ratio). Throws InvalidDataException past either bound.
        /// </summary>
        public static byte[] DecompressImage(byte[] compressedBytes)
        {
            var ratioBound = (long)compressedBytes.Length * MaxImageExpansionRatio;
            var limit = (int)Math.Min(MaxDecompressedImageBytes, Math.Max(64 * 1024, ratioBound));
            return compressedBytes.ToDecompress(limit);
        }

        /// <summary>
        /// Takes compressed base 64 image and decompresses it and returns byte array.
        /// </summary>
        /// <returns></returns>
        [HttpPost("GetImageUncompressedByte")]
        [RequestSizeLimit(MaxCompressedImageRequestBytes)] // VX-22
        public async Task<string> GetUncompressedByte([FromBody] string jsonData)
        {
            try
            {
                var compressedBase64 = jsonData;

                byte[] compressedBytes = compressedBase64.FromBase64ToByteArray();

                byte[] decompressedBytes = DecompressImage(compressedBytes); // VX-22: bounded (was unbounded)

                return JsonConvert.SerializeObject(new { Success = true, Message = "Success", ImageByteArray = decompressedBytes });
            }
            catch (Exception ex)
            {
                // VX-22: no exception detail to the caller (it returned the full exception text).
                Utilities.ErrorLogUtility.LogError($"GetImageUncompressedByte failed: {ex.Message}", "V2Controller.GetUncompressedByte()");
                return JsonConvert.SerializeObject(new { Success = false, Message = "Error: invalid or oversized compressed image." });
            }
        }

        /// <summary>
        /// Takes compressed base 64 image and decompresses it and returns base64 string.
        /// </summary>
        /// <returns></returns>
        [HttpPost("GetImageUncompressedBase")]
        [RequestSizeLimit(MaxCompressedImageRequestBytes)] // VX-22
        public async Task<string> GetImageUncompressedBase([FromBody] string jsonData)
        {
            try
            {
                var compressedBase64 = jsonData;

                byte[] compressedBytes = compressedBase64.FromBase64ToByteArray();

                string decompressedBase64 = DecompressImage(compressedBytes).ToBase64(); // VX-22: bounded (was unbounded)

                return JsonConvert.SerializeObject(new { Success = true, Message = "Success", ImageBase64 = decompressedBase64 });
            }
            catch (Exception ex)
            {
                // VX-22: no exception detail to the caller.
                Utilities.ErrorLogUtility.LogError($"GetImageUncompressedBase failed: {ex.Message}", "V2Controller.GetImageUncompressedBase()");
                return JsonConvert.SerializeObject(new { Success = false, Message = "Error: invalid or oversized compressed image." });
            }
        }

    }
}
