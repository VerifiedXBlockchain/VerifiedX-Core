using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Models.SmartContracts;
using VerifiedXCore.P2P;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Spectre.Console;
using System;
using System.Drawing;
using System.Security.Principal;

namespace VerifiedXCore.Controllers
{
    [ActionFilterController]
    [Route("rsapi/[controller]")]
    [Route("rsapi/[controller]/{somePassword?}")]
    [ApiController]
    public class RSV1Controller : ControllerBase
    {
        /// <summary>
        /// VX-14: the reserve account as the API shows it. Never the entity: no PrivateKey / EncryptedDecryptKey
        /// ciphertext and no GetKey / GetPrivKey. IsUnlocked / UnlockExpiresAt replace reading GetKey != "0".
        /// </summary>
        private static object ToView(ReserveAccount a)
        {
            var unlocked = ReserveAccount.TryGetActiveUnlock(a.Address, out var unlock);
            return new
            {
                a.Id,
                a.Address,
                a.PublicKey,
                a.RecoveryAddress,
                a.AvailableBalance,
                a.LockedBalance,
                a.TotalBalance,
                a.IsNetworkProtected,
                IsUnlocked = unlocked,
                UnlockExpiresAt = unlocked ? unlock!.DeleteAfterTime : 0L
            };
        }

        /// <summary>
        /// Dumps out all reserve accounts locally stored.
        /// </summary>
        /// <returns></returns>
        [HttpGet("GetAllReserveAccounts")]
        public async Task<string> GetAllReserveAccounts()
        {
            var output = "Command not recognized."; // this will only display if command not recognized.

            var reserveAccounts = ReserveAccount.GetReserveAccounts();
            if (reserveAccounts?.Count() > 0)
            {
                output = JsonConvert.SerializeObject(new { Success = true, Message = $"{reserveAccounts?.Count()} Found!", ReserveAccounts = reserveAccounts!.Select(ToView).ToList() });
            }
            else
            {
                output = JsonConvert.SerializeObject(new { Success = false, Message = "No Accounts" });
            }

            return output;
        }

        /// <summary>
        /// Dumps out a specific reserve account locally stored.
        /// </summary>
        /// <param name="address"></param>
        /// <returns></returns>
        [HttpGet("GetReserveAccountInfo/{address}")]
        public async Task<string> GetReserveAccountInfo(string address)
        {
            var output = "Command not recognized."; // this will only display if command not recognized.

            var reserveAccount = ReserveAccount.GetReserveAccountSingle(address);
            if (reserveAccount != null)
            {
                output = JsonConvert.SerializeObject(new { Success = true, Message = $"Account Found!", ReserveAccount = ToView(reserveAccount) });
            }
            else
            {
                output = JsonConvert.SerializeObject(new { Success = false, Message = "No Account Found." });
            }

            return output;
        }

        /// <summary>
        /// Dumps out a specific reserve account locally stored.
        /// </summary>
        /// <param name="scUID"></param>
        /// <param name="address"></param>
        /// <param name="password"></param>
        /// <returns></returns>
        [HttpGet("GetReserveAccountNFTAssets/{scUID}/{address}/{**password}")]
        public async Task<string> GetReserveAccountNFTAssets(string scUID,string address, string password)
        {
            var output = "Command not recognized."; // this will only display if command not recognized.
            var aqDB = AssetQueue.GetAssetQueue();
            if(aqDB == null)
                return JsonConvert.SerializeObject(new { Success = false, Message = "Asset Queue DB Null." });

            var aq = aqDB.Query().Where(x => x.SmartContractUID == scUID).FirstOrDefault(); 

            if(aq == null)
                return JsonConvert.SerializeObject(new { Success = false, Message = "Did not find an active Asset Queue record. Please wait 30 seconds and try again." });

            var fromAddress = ReserveAccount.GetReserveAccountSingle(address);

            if(fromAddress == null)
                return JsonConvert.SerializeObject(new { Success = false, Message = "No ReserveAccount Found." });

            var privateKey = ReserveAccount.GetPrivateKey(fromAddress, password, true);

            if(privateKey == null)
                return JsonConvert.SerializeObject(new { Success = false, Message = "Password or Private Key did not match. Please try entering password again." });

            var preSig = SignatureService.CreateSignature(aq.SmartContractUID, privateKey, fromAddress.PublicKey);

            var result = await NFTAssetFileUtility.DownloadAssetFromBeacon(aq.SmartContractUID, aq.Locator, preSig, aq.MD5List);

            if(result == "Success")
            {
                aq.IsComplete = true;
                aq.Attempts = 0;
                aq.RoomNeeded = null; // asked for again: its beacon is asked whatever room the download waited for
                aq.NextAttempt = DateTime.UtcNow;
                aqDB.UpdateSafe(aq);

                output = JsonConvert.SerializeObject(new { Success = true, Message = "Assets have been queued for download. Please check logs if you do not start to see them." });
            }
            else
            {
                output = JsonConvert.SerializeObject(new { Success = false, Message = "Assets failed to Queue for download. Please check logs for more details." });
            }
            
            

            return output;
        }

        /// <summary>
        /// Dumps out all reserve transactions locally stored. Optional address filter.
        /// vBTC V2 rows carry the vBTC amount inside Data (the VFX Amount is 0), so those
        /// fields are decoded and projected alongside the raw row for UI use.
        /// </summary>
        /// <returns></returns>
        [HttpGet("GetReserveTransactions/{address}")]
        [HttpGet("GetReserveTransactions")]
        public async Task<string> GetReserveTransactions(string? address = null)
        {
            var output = "Command not recognized."; // this will only display if command not recognized.

            var rTXs = ReserveTransactions.GetReserveTransactionsDb();
            if (rTXs != null)
            {
                var rtxList = string.IsNullOrWhiteSpace(address)
                    ? rTXs.Query().Where(x => true).ToEnumerable().ToList()
                    : rTXs.Query().Where(x => x.FromAddress == address || x.ToAddress == address).ToEnumerable().ToList();
                if(rtxList.Any())
                {
                    var projected = rtxList.Select(rtx =>
                    {
                        string? vbtcContractUID = null;
                        decimal? vbtcAmount = null;
                        if (rtx.TransactionType == TransactionType.VBTC_V2_TRANSFER && !string.IsNullOrEmpty(rtx.Data))
                        {
                            try
                            {
                                var jobj = Newtonsoft.Json.Linq.JObject.Parse(rtx.Data);
                                vbtcContractUID = jobj["ContractUID"]?.ToObject<string>();
                                vbtcAmount = jobj["Amount"]?.ToObject<decimal?>();
                            }
                            catch { }
                        }
                        // Back-compat: original field names keep their original types (int
                        // enums, raw Data) for out-of-repo consumers; human-readable names
                        // and the decoded vBTC fields are ADDITIVE.
                        return new
                        {
                            rtx.Hash,
                            rtx.FromAddress,
                            rtx.ToAddress,
                            rtx.Amount,
                            rtx.Fee,
                            rtx.Nonce,
                            rtx.Height,
                            rtx.Timestamp,
                            rtx.ConfirmTimestamp,
                            rtx.UnlockTime,
                            rtx.Data,
                            rtx.TransactionType,
                            rtx.ReserveTransactionStatus,
                            TransactionTypeName = rtx.TransactionType.ToString(),
                            ReserveTransactionStatusName = rtx.ReserveTransactionStatus.ToString(),
                            VbtcContractUID = vbtcContractUID,
                            VbtcAmount = vbtcAmount
                        };
                    }).ToList();

                    output = JsonConvert.SerializeObject(new { Success = true, Message = $"{projected.Count} Found!", ReserveTransactions = projected }, Formatting.Indented);
                }
                else
                {
                    output = JsonConvert.SerializeObject(new { Success = false, Message = "No TXs" });
                }
            }
            else
            {
                output = JsonConvert.SerializeObject(new { Success = false, Message = "No TXs" });
            }

            return output;
        }

        /// <summary>
        /// Dumps out all reserve accounts locally stored.
        /// </summary>
        /// <param name="restoreCode"></param>
        /// <returns></returns>
        [HttpGet("DecodeRestoreCode/{restoreCodeBase}")]
        public async Task<string> DecodeRestoreCode(string restoreCodeBase)
        {
            var output = "Command not recognized."; // this will only display if command not recognized.

            if(restoreCodeBase != null)
            {
                var restoreCode = restoreCodeBase.ToStringFromBase64().Split("//");
                var rsrvKey = restoreCode[0];
                var recoveryKey = restoreCode[1];

                if (restoreCode.Length == 2)
                {
                    output = JsonConvert.SerializeObject(new { Success = true, Message = $"Restore Code Decoded", ReserveAccountPrivateKey = rsrvKey, RBXRecoveryAccountPrivateKey = recoveryKey }, Formatting.Indented);
                }
                else
                {
                    output = JsonConvert.SerializeObject(new { Success = false, Message = "Improper Restore Code" }, Formatting.Indented);
                }
            }
            

            return output;
        }

        /// <summary>
        /// Produces a new reserve address
        /// </summary>
        /// <returns></returns>
        [HttpPost("NewReserveAddress")]
        public async Task<string> NewReserveAddress([FromBody] object jsonData)
        {
            var output = "";
            try
            {
                if(jsonData != null)
                {
                    var rsrvAccountPayload = JsonConvert.DeserializeObject<ReserveAccount.ReserveAccountCreatePayload>(jsonData.ToString());
                    if(rsrvAccountPayload != null)
                    {
                        var result = ReserveAccount.CreateNewReserveAccount(rsrvAccountPayload.Password, rsrvAccountPayload.StoreRecoveryAccount);
                        if(result != null)
                        {
                            output = JsonConvert.SerializeObject(new { Success = true, Message = "Reserve Account Created", ReserveAccount = result }, Formatting.Indented);
                            return output;
                        }
                    }
                    else
                    {
                        output = JsonConvert.SerializeObject(new { Success = false, Message = "Failed to deserialize payload" }, Formatting.Indented);
                    }
                }
                else
                {
                    output = JsonConvert.SerializeObject(new { Success = false, Message = "Json Payload was empty." }, Formatting.Indented);
                }
                
            }
            catch (Exception ex)
            {
                output = JsonConvert.SerializeObject(new { Success = false, Message = $"Unknown Error. Error: {ApiErrorText.For(ex)}" }, Formatting.Indented);
            }

            return output;
        }

        /// <summary>
        /// Send a reserve transaction. Specify from, to, and amount
        /// </summary>
        /// <returns></returns>
        [HttpPost("SendReserveTransaction")]
        public async Task<string> SendReserveTransaction([FromBody] object jsonData)
        {
            var output = "";
            try
            {
                if (jsonData != null)
                {
                    var sendTxPayload = JsonConvert.DeserializeObject<ReserveAccount.SendTransactionPayload>(jsonData.ToString());
                    if(sendTxPayload != null)
                    {
                        var fromAddress = sendTxPayload.FromAddress;
                        var toAddress = sendTxPayload.ToAddress;
                        var amount = sendTxPayload.Amount * 1.0M; //ensure it is decimal formatted
                        var password = sendTxPayload.DecryptPassword;

                        if(fromAddress.StartsWith("xRBX") && toAddress.StartsWith("xRBX"))
                        {
                            output = JsonConvert.SerializeObject(new { Success = false, Message = "Reserve accounts cannot send to another Reserve Account." });
                            return output;
                        }

                        var addrCheck = AddressValidateUtility.ValidateAddress(toAddress);

                        if (addrCheck == false)
                        {
                            output = JsonConvert.SerializeObject(new { Success = false, Message = "This is not a valid VFX address to send to. Please verify again." });
                            return output;
                        }

                        var result = await ReserveAccount.CreateReserveTx(sendTxPayload);
                        output = JsonConvert.SerializeObject(new { Success = result.Item1 != null ? true : false, Message = result.Item1 != null ? $"Success! TX ID: {result.Item1.Hash}" : result.Item2 });
                        return output;

                    }
                    else
                    {
                        output = JsonConvert.SerializeObject(new { Success = false, Message = "Failed to deserialize payload" });
                    }
                }
                else
                {
                    output = JsonConvert.SerializeObject(new { Success = false, Message = "Json Payload was empty." });
                }
            }
            catch(Exception ex)
            {
                output = JsonConvert.SerializeObject(new { Success = false, Message = $"Unknown Error. Error: {ApiErrorText.For(ex)}" });
            }

            return output;
        }

        /// <summary>
        /// Send a reserve nft transfer transaction. Specify from, to, nft scuid, backupURL, and password
        /// </summary>
        /// <returns></returns>
        [HttpPost("ReserveTransferNFT")]
        public async Task<string> ReserveTransferNFT([FromBody] object jsonData)
        {
            var output = "";
            try
            {
                if(jsonData == null)
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Json Payload was empty." });

                var sendNFTTransferPayload = JsonConvert.DeserializeObject<ReserveAccount.SendNFTTransferPayload>(jsonData.ToString());
                if (sendNFTTransferPayload == null)
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Json Payload could not be deserialized." });

                var toAddress = sendNFTTransferPayload.ToAddress;
                var backupURL = sendNFTTransferPayload.BackupURL;

                var fromAddress = ReserveAccount.GetReserveAccountSingle(sendNFTTransferPayload.FromAddress);

                if (fromAddress == null)
                    return JsonConvert.SerializeObject(new { Success = false, Message = "From Address was not found in wallet. You may only send from addresses you own locally." });

                if (fromAddress.Address.StartsWith("xRBX") && toAddress.StartsWith("xRBX"))
                {
                    output = JsonConvert.SerializeObject(new { Success = false, Message = "Reserve accounts cannot send to another Reserve Account." });
                    return output;
                }

                var keyString = ReserveAccount.GetPrivateKey(sendNFTTransferPayload.FromAddress, sendNFTTransferPayload.DecryptPassword);

                if (keyString == null)
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Unable to get private key. Please ensure account is in wallet, and password was correct." });

                var key = ReserveAccount.GetPrivateKey(keyString);

                if (key == null)
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Unable to get private key. Please ensure account is in wallet, and password was correct." });

                var sc = SmartContractMain.SmartContractData.GetSmartContract(sendNFTTransferPayload.SmartContractUID);

                if (sc == null)
                    return JsonConvert.SerializeObject(new { Success = false, Message = $"Could not find smart contract with UID of {sendNFTTransferPayload.SmartContractUID}" });

                if (!sc.IsPublished)
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Smart contract found, but has not been minted." });

                var result = await ReserveAccount.CreateReserveNFTTransferTx(sendNFTTransferPayload);

                output = JsonConvert.SerializeObject(new { Success = result.Item1, Message = $"{result.Item2}" });
            }
            catch (Exception ex)
            {
                output = JsonConvert.SerializeObject(new { Result = "Fail", Message = $"Unknown Error Occurred. Error: {ApiErrorText.For(ex)}" });
                SCLogUtility.Log($"Unknown Error Transfering NFT. Error: {ex.ToString()}", "SCV1Controller.TransferNFT()");
            }

            return output;
        }

        /// <summary>
        /// Send a reserve transaction. Specify from, to, and amount
        /// </summary>
        /// <param name="address"></param>
        /// <param name="password"></param>
        /// <returns></returns>
        [HttpGet("PublishReserveAccount/{address}/{**password}")]
        public async Task<string> PublishReserveAccount(string address, string password)
        {
            var output = "";
            try
            {
                var account = ReserveAccount.GetReserveAccountSingle(address);

                if(account == null)
                    return JsonConvert.SerializeObject(new { Success = false, Message = $"Account cannot be null" });

                if(account.AvailableBalance < 5) 
                    return JsonConvert.SerializeObject(new { Success = false, Message = $"Account must have a balance of 5 VFX." });

                if(account.IsNetworkProtected)
                    return JsonConvert.SerializeObject(new { Success = false, Message = $"Account has already been published to the network." });

                var result = await ReserveAccount.CreateReservePublishTx(account, password);

                if(result.Item1 == null)
                    return JsonConvert.SerializeObject(new { Success = false, Message = $"{result.Item2}" });

                output = JsonConvert.SerializeObject(new { Success = true, Message = $"Success! TX ID: {result.Item1.Hash}", result.Item1.Hash });
            }
            catch (Exception ex)
            {
                output = JsonConvert.SerializeObject(new { Success = false, Message = $"Unknown Error. Error: {ApiErrorText.For(ex)}" });
            }

            return output;
        }

        /// <summary>
        /// Call Back a Reserve Account Transaction
        /// </summary>
        /// <param name="hash"></param>
        /// <param name="password"></param>
        /// <returns></returns>
        [HttpGet("CallBackReserveAccountTx/{hash}/{**password}")]
        public async Task<string> CallBackReserveAccountTx(string hash, string password)
        {
            var output = "";
            try
            {
                var tx = ReserveTransactions.GetTransactions(hash);

                if(tx == null)
                    return JsonConvert.SerializeObject(new { Success = false, Message = $"Could not find a Reserve TX with the hash: {hash}" });

                var address = tx.FromAddress;

                var account = ReserveAccount.GetReserveAccountSingle(address);

                if (account == null)
                    return JsonConvert.SerializeObject(new { Success = false, Message = $"Account cannot be null." });


                var result = await ReserveAccount.CreateReserveCallBackTx(account, password, tx.Hash);

                if (result.Item1 == null)
                    return JsonConvert.SerializeObject(new { Success = false, Message = $"{result.Item2}" });

                output = JsonConvert.SerializeObject(new { Success = true, Message = $"Success! TX ID: {result.Item1.Hash}", result.Item1.Hash });
            }
            catch (Exception ex)
            {
                output = JsonConvert.SerializeObject(new { Success = false, Message = $"Unknown Error. Error: {ApiErrorText.For(ex)}" });
            }

            return output;
        }

        /// <summary>
        /// Recover a Reserve Accounts entire chain worth (NFTs and VFX) to Recovery Account
        /// </summary>
        /// <param name="recoveryPhrase"></param>
        /// <param name="address"></param>
        /// <param name="password"></param>
        /// <param name="take">Optional: contract ids of the reserve's tokens to bring first when the recovery address is full, separated by commas</param>
        /// <param name="leave">Optional: contract ids of the recovery address's tokens that may go onto the reserve in their place, separated by commas</param>
        /// <returns></returns>
        [HttpGet("RecoverReserveAccountTx/{recoveryPhrase}/{address}/{**password}")]
        public async Task<string> RecoverReserveAccountTx(string recoveryPhrase, string address, string password, [FromQuery] string? take = null, [FromQuery] string? leave = null)
        {
            var output = "";
            try
            {
                var account = ReserveAccount.GetReserveAccountSingle(address);

                if (account == null)
                    return JsonConvert.SerializeObject(new { Success = false, Message = $"Account cannot be null." });

                var expected = await RecoveryReceipts.ExpectedToStay(address, Ids(take), Ids(leave));
                var result = await ReserveAccount.CreateReserveRecoverTx(account, password, recoveryPhrase, Ids(take), Ids(leave));

                if (result.Item1 == null)
                    return JsonConvert.SerializeObject(new { Success = false, Message = $"{result.Item2}" });

                output = JsonConvert.SerializeObject(new
                {
                    Success = true,
                    Message = $"The Recover() was sent and is not in a block yet. TX ID: {result.Item1.Hash}. "
                        + (expected == null ? "This node could not tell beforehand whether anything stays on the reserve. "
                            : expected.Value.Warning is { } warning ? warning + " "
                            : expected.Value.Stays.Count > 0 ? $"As things stand, {expected.Value.Stays.Count} thing(s) will be on the reserve after it: see ExpectedToStay. " : "")
                        + "Its receipt (GetRecoveryReceipt) says what moved and when it is complete.",
                    result.Item1.Hash,
                    ExpectedToStay = expected?.Stays.Select(RecoveryReceipts.Show).ToList(),
                });
            }
            catch (Exception ex)
            {
                output = JsonConvert.SerializeObject(new { Success = false, Message = $"Unknown Error. Error: {ApiErrorText.For(ex)}" });
            }

            return output;
        }

        private static string[]? Ids(string? list) => string.IsNullOrWhiteSpace(list) ? null : list.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        private static string Busy => JsonConvert.SerializeObject(new { Success = false, Message = "This node is applying blocks right now. Ask again in a moment." });

        /// <summary>
        /// What a Recover() of a reserve would move in the next block, what would stay and why. Takes the address alone: for any reserve on the
        /// chain, without a key, and nothing is sent.
        /// </summary>
        /// <param name="address">The reserve's address</param>
        /// <param name="take">Optional: as in RecoverReserveAccountTx</param>
        /// <param name="leave">Optional: as in RecoverReserveAccountTx</param>
        /// <param name="from">Optional: where the list goes on, the More of the answer before</param>
        /// <returns></returns>
        [HttpGet("GetRecoveryPreview/{address}")]
        public async Task<string> GetRecoveryPreview(string address, [FromQuery] string? take = null, [FromQuery] string? leave = null, [FromQuery] string? from = null)
        {
            try
            {
                if (!address.StartsWith("xRBX", StringComparison.Ordinal))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "A reserve account's address starts with xRBX." });
                if (!string.IsNullOrEmpty(from) && !StateData.IsPreviewPlace(address, from))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "from is the More of an earlier answer about this reserve." });
                var none = new object();
                var answer = await RecoveryReceipts.Steady(() => StateData.PreviewRecovery(address, Ids(take), Ids(leave), from) is { } preview ? RecoveryReceipts.View(address, preview, whole: string.IsNullOrEmpty(from) && preview.More == null) : none);
                return answer == null ? Busy
                    : ReferenceEquals(answer, none) ? JsonConvert.SerializeObject(new { Success = false, Message = "The chain knows no reserve account with this address." })
                    : JsonConvert.SerializeObject(answer);
            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { Success = false, Message = $"Unknown Error. Error: {ApiErrorText.For(ex)}" });
            }
        }

        /// <summary>
        /// What the blocks did of a Recover(): what moved, what stayed and why, and how far it is. Kept by this node for the reserves of its
        /// wallet and for every Recover() sent through it.
        /// </summary>
        /// <param name="hashOrAddress">The Recover()'s transaction hash, or the reserve's address for its latest one</param>
        /// <param name="page">Optional: the page of what moved, from 1</param>
        /// <returns></returns>
        [HttpGet("GetRecoveryReceipt/{hashOrAddress}")]
        public async Task<string> GetRecoveryReceipt(string hashOrAddress, [FromQuery] int page = 1)
        {
            try
            {
                var none = new object();
                var answer = await RecoveryReceipts.Steady(() => RecoveryReceipts.Find(hashOrAddress, Math.Max(1, page)) ?? none);
                return answer == null ? Busy
                    : ReferenceEquals(answer, none) ? JsonConvert.SerializeObject(new { Success = false, Status = nameof(RecoveryReceipts.Statuses.Unknown),
                        Message = "This node has no record of such a Recover(). It keeps those of its wallet's reserves and those sent through it. By the reserve's address it also says whether a recovery goes on." })
                    : JsonConvert.SerializeObject(answer);
            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { Success = false, Message = $"Unknown Error. Error: {ApiErrorText.For(ex)}" });
            }
        }

        /// <summary>
        /// Restores a reserve address to a wallet with recovery info
        /// </summary>
        /// <returns></returns>
        [HttpPost("RestoreReserveAddress")]
        public async Task<string> RestoreReserveAddress([FromBody] object jsonData)
        {
            var output = "[]";

            try
            {
                if (jsonData == null)
                    output = JsonConvert.SerializeObject(new { Success = false, Message = "Json Payload was empty." });
                
                var rsrvAccountPayload = JsonConvert.DeserializeObject<ReserveAccount.ReserveAccountRestorePayload>(jsonData.ToString());
                if (rsrvAccountPayload == null)
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Failed to deserialize payload" });
                

                if(rsrvAccountPayload.OnlyRestoreRecovery)
                {
                    var restoreCode = rsrvAccountPayload.RestoreCode.ToStringFromBase64().Split("//");
                    var recoveryKey = restoreCode[1];

                    var account = await AccountData.RestoreAccount(recoveryKey, rsrvAccountPayload.RescanForTx);

                    if (account == null)
                    {
                        output = "NAC";
                    }
                    else if (account.Address == null || account.Address == "")
                    {
                        output = "NAC";
                    }
                    else
                    {
                        output = JsonConvert.SerializeObject(new { Success = true, Message = "Recovery Account Restored", Account = account });
                        return output;
                    }
                }
                else
                {
                    var result = await ReserveAccount.RestoreReserveAccount(rsrvAccountPayload.RestoreCode, rsrvAccountPayload.Password, rsrvAccountPayload.StoreRecoveryAccount, rsrvAccountPayload.RescanForTx);
                    if (result != null)
                    {
                        output = JsonConvert.SerializeObject(new { Success = true, Message = "Reserve Account Restored", ReserveAccount = result, Warning = ReserveAccount.CrossNetworkKeyWarning });
                        return output;
                    }
                }
            }
            catch (Exception ex)
            {
                output = JsonConvert.SerializeObject(new { Success = false, Message = $"Unknown Error. Error: {ApiErrorText.For(ex)}" });
            }

            return output;
        }

        /// <summary>
        /// Unlocks a reserve account.
        /// </summary>
        /// <param name="address"></param>
        /// <param name="unlockTime"></param>
        /// <param name="password"></param>
        /// <returns></returns>
        [HttpGet("UnlockReserveAccount/{address}/{unlockTime}/{**password}")]
        public async Task<string> UnlockReserveAccount(string address, int unlockTime, string password)
        {
            // VX-14: an expired entry does not count as unlocked (it is removed here).
            if (ReserveAccount.TryGetActiveUnlock(address, out _))
                return JsonConvert.SerializeObject(new { Success = true, Message = $"Reserve Account is already unlocked", AlreadyUnlocked = true });

            if(unlockTime < 0)
                return JsonConvert.SerializeObject(new { Success = false, Message = "Unlock time cannot be less than zero.", AlreadyUnlocked = false });

            var key = ReserveAccount.GetPrivateKey(address, password);

            if (key == null)
                return JsonConvert.SerializeObject(new { Success = false, Message = "Key could not be created from password.", AlreadyUnlocked = false });

            // VX-14: derive the address straight from the decrypted key (same parse as signing). This used to build a
            // throwaway reserve account (a second password wrap and a new recovery account) just to read its address.
            if (ReserveAccount.AddressFromPrivateKeyHex(key) != address)
                return JsonConvert.SerializeObject(new { Success = false, Message = "Provided details were not correct. Please try a different password or address.", AlreadyUnlocked = false });

            // VX-14: the window is a real number of minutes (the default config gave 0, i.e. "unlocked for 0 minutes"
            // while the key stayed readable until the sweep ran). The message reports the window actually applied.
            var unlockMinutes = ReserveAccount.ReserveUnlockMinutes;
            var rAUK = new ReserveAccountUnlockKey {
                DeleteAfterTime = TimeUtil.GetTime(0, unlockMinutes, 0, 0),
                Password = password.ToSecureString(),
                UnlockTimeHours = unlockTime
            };

            Globals.ReserveAccountUnlockKeys[address] = rAUK;

            return JsonConvert.SerializeObject(new { Success = true, Message = $"Reserve Account has been unlocked for {unlockMinutes} minutes.", AlreadyUnlocked = false, UnlockExpiresAt = rAUK.DeleteAfterTime });
        }
    }
}
