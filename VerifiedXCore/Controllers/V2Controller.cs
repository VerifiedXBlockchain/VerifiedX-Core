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
        /// Gets VFX and token balances. Each page repeats the account totals. Pass X-Next back as after for more tokens.
        /// </summary>
        /// <returns></returns>
        [HttpGet]
        [Route("GetBalances")]
        public async Task<string> GetBalances([FromQuery] long after = 0)
        {
            var accounts = AccountData.GetAccounts();
            var rAccounts = ReserveAccount.GetReserveAccounts();

            // Negative continuations count token entries in the accounts. Positive ones name a wallet copy.
            // Read the accounts first, then fill any remaining places from the copies held here.
            long entries = 0;
            var remaining = WalletRecordPage.Size;
            var moreEntries = false;
            List<TokenAccount> PageOf(List<TokenAccount>? source)
            {
                var page = new List<TokenAccount>();
                if (after > 0 || source == null || moreEntries) return page;
                foreach (var token in source)
                {
                    if (remaining == 0) { moreEntries = true; break; }
                    if (entries++ + after < 0) continue;
                    page.Add(new TokenAccount
                    {
                        SmartContractUID = token.SmartContractUID,
                        Balance = token.Balance, LockedBalance = token.LockedBalance, DecimalPlaces = token.DecimalPlaces,
                        TokenName = TokenAccount.Cut(token.TokenName, Services.LedgerIntegrityRules.MaxTokenNameLength),
                        TokenTicker = TokenAccount.Cut(token.TokenTicker, Services.LedgerIntegrityRules.MaxTokenTickerLength)
                    });
                    remaining--;
                }
                return page;
            }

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
                            TokenAccounts = PageOf(stateAccount.TokenAccounts)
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
                                TokenAccounts = PageOf(stateAccount.TokenAccounts)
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

                var copies = SmartContractMain.SmartContractData.GetSCs();
                if (moreEntries || (remaining == 0 && copies.Count() > 0))
                    Response.Headers["X-Next"] = (-entries).ToString();
                else if (remaining > 0)
                {
                    var ids = WalletRecordPage.Ids(copies, Math.Max(0, after), out var next, remaining);
                    if (next != null) Response.Headers["X-Next"] = next.ToString();
                    foreach (var id in ids)
                    {
                        var sc = copies.FindById(id);
                        if (sc?.Features == null || sc.Features.Any(f => f?.FeatureName == FeatureName.Tokenization ||
                            f?.FeatureName == FeatureName.TokenizationV2)) continue;
                        if (sc.Features.FirstOrDefault(f => f?.FeatureName == FeatureName.Token)?.FeatureFeatures is not TokenFeature token)
                            continue;
                        var state = SmartContractStateTrei.GetSmartContractState(sc.SmartContractUID);
                        if (state == null) continue;
                        var owner = accountBalanceList.FirstOrDefault(a => a.Address == state.OwnerAddress);
                        if (owner == null || owner.TokenAccounts.Any(t => t.SmartContractUID == sc.SmartContractUID)) continue;
                        // An earlier page may already have shown the owner's actual holding.
                        if (after != 0 && StateData.GetSpecificAccountStateTrei(owner.Address)?.TokenAccounts?
                            .Any(t => t.SmartContractUID == sc.SmartContractUID) == true) continue;
                        owner.TokenAccounts.Add(new TokenAccount
                        {
                            SmartContractUID = sc.SmartContractUID,
                            DecimalPlaces = token.TokenDecimalPlaces,
                            TokenName = TokenAccount.Cut(token.TokenName, Services.LedgerIntegrityRules.MaxTokenNameLength),
                            TokenTicker = TokenAccount.Cut(token.TokenTicker, Services.LedgerIntegrityRules.MaxTokenTickerLength)
                        });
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
