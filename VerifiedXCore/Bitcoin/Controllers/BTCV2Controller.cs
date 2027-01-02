using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using NBitcoin;
using NBitcoin.Protocol;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.ElectrumX;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Controllers;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Models.SmartContracts;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using System;
using System.Collections.Generic;
using System.Net;
using System.Security.Principal;
using System.Text.RegularExpressions;
using static VerifiedXCore.Globals;

namespace VerifiedXCore.Bitcoin.Controllers
{
    [ActionFilterController]
    [Route("btcapi/[controller]")]
    [ApiController]
    public class BTCV2Controller : ControllerBase
    {
        /// <summary>
        /// Check Status of API
        /// </summary>
        /// <returns></returns>
        [HttpGet]
        public IEnumerable<string> Get()
        {
            return new string[] { "VFX/BTC-Wallet", "BTC API Standard V2" };
        }

        /// <summary>
        /// Get Default Address Type
        /// </summary>
        /// <returns></returns>
        [HttpGet("GetDefaultAddressType")]
        public async Task<string> GetDefaultAddressType()
        {
            return JsonConvert.SerializeObject(new { Success = true, Message = $"", AddressType = Globals.ScriptPubKeyType.ToString() });
        }

        /// <summary>
        /// Produces a new address
        /// </summary>
        /// <returns></returns>
        [HttpGet("GetNewAddress")]
        public async Task<string> GetNewAddress()
        {           
            var account = BitcoinAccount.CreateAddress();
            if (account == null)
                return JsonConvert.SerializeObject(new { Success = false, Message = "No address was created: the wallet is encrypted and locked." });

            LogUtility.Log("New Address Created: " + account.Address, "BTCV2Controller.GetNewAddress()");

            // VX-13: the one deliberate key hand-off (new address); refused while locked by the BB-3 gate, and the key
            // is sealed at rest when the wallet is encrypted.
            var newKeyHex = BitcoinKeystore.GetPrivateKeyHex(account);
            if (newKeyHex == null)
                return JsonConvert.SerializeObject(new { Success = false, Message = "You must type in your encryption password first!" });
            return JsonConvert.SerializeObject(new { Success = true, Message = $"New Address Added", account.Address, PrivateKey = newKeyHex, WifKey = BitcoinKeystore.GetWif(account) });
        }

        /// <summary>
        /// Imports Address from Key
        /// </summary>
        /// <returns></returns>
        [HttpPost("ImportPrivateKey")]
        [ThisMachineOnly]
        public async Task<string> ImportPrivateKey([FromBody] ImportBitcoinKeyRequest request)
        {
            var (privateKey, addressFormat) = (request.PrivateKey, request.AddressFormat);
            if (privateKey?.Length < 50)
            {
                return JsonConvert.SerializeObject(new { Success = false, Message = $"Incorrect key format. Please try again." }); ;
            }

            ScriptPubKeyType scriptPubKeyType = addressFormat == Bitcoin.BitcoinAddressFormat.SegwitP2SH ? NBitcoin.ScriptPubKeyType.SegwitP2SH :
                addressFormat == Bitcoin.BitcoinAddressFormat.Segwit ? NBitcoin.ScriptPubKeyType.Segwit : NBitcoin.ScriptPubKeyType.TaprootBIP86;

            bool stored;
            try
            {
                //hex key
                stored = privateKey.Length > 58
                    ? BitcoinAccount.ImportPrivateKey(privateKey, scriptPubKeyType)
                    : BitcoinAccount.ImportPrivateKeyWIF(privateKey, scriptPubKeyType);
            }
            catch (Exception ex) when (ex is FormatException or ArgumentException or OverflowException) // text that is no key, or one of another network
            {
                return JsonConvert.SerializeObject(new { Success = false, Message = $"Incorrect key format. Please try again." });
            }
            if (!stored)
                return JsonConvert.SerializeObject(new { Success = false, Message = "The key was not imported (already present, or the wallet is encrypted and locked)." });

            LogUtility.Log("Key Import Successful.", "BTCV2Controller.GetNewAddress()");

            return JsonConvert.SerializeObject(new { Success = true, Message = $"New address has been imported." });
        }
        /// <summary>
        /// Get all addresses
        /// </summary>
        /// <returns></returns>
        [HttpGet("GetBitcoinAccountList/{omitKeys?}")]
        public async Task<string> GetBitcoinAccountList(bool? omitKeys = false)
        {
            var btcAccounts = BitcoinAccount.GetBitcoinAccounts();

            if (btcAccounts == null)
                return JsonConvert.SerializeObject(new { Success = true, Message = $"No Account Found For this Address." });

            if (omitKeys.Value)
            {
                btcAccounts.ForEach(x => {
                    x.PrivateKey = "REMOVED";
                    x.WifKey = "REMOVED";
                });
            }

            return JsonConvert.SerializeObject(new { Success = true, Message = $"Accounts Founds", BitcoinAccounts = btcAccounts });
        }

        /// <summary>
        /// Get address 
        /// </summary>
        /// <returns></returns>
        [HttpGet("GetBitcoinAccount/{address}/{omitKeys?}")]
        public async Task<string> GetBitcoinAccount(string address, bool? omitKeys = false)
        {
            if (address == null)
            {
                return JsonConvert.SerializeObject(new { Success = false, Message = $"address cannot be null." }); ;
            }

            var btcAccount = BitcoinAccount.GetBitcoinAccount(address);

            if (btcAccount == null)
                return JsonConvert.SerializeObject(new { Success = true, Message = $"No Account Found For this Address." });

            if(omitKeys.Value)
            {
                btcAccount.PrivateKey = "REMOVED";
                btcAccount.WifKey = "REMOVED";
            }

            return JsonConvert.SerializeObject(new { Success = true, Message = $"Account Found", BitcoinAccount = btcAccount });
        }

        /// <summary>
        /// Resets bitcoin accounts and their UTXOs
        /// </summary>
        /// <returns></returns>
        [HttpGet("ResetAccount")]
        public async Task<string> ResetAccount()
        {
            //Only can do once every 5 mins
            var now = DateTime.Now;
            var nextRun = Globals.LastRanBTCReset.AddMinutes(5);
            if(now < nextRun)
            {
                return JsonConvert.SerializeObject(new { Success = false, Message = $"Last ran at: {Globals.LastRanBTCReset}. Cannot reset again until: {nextRun}", NextRunTimeAllowed = nextRun });
            }

            var btcUtxoDb = BitcoinUTXO.GetBitcoinUTXO();
            if (btcUtxoDb != null)
                btcUtxoDb.DeleteAllSafe();

            var btcAccounts = BitcoinAccount.GetBitcoinAccounts();

            if (btcAccounts?.Count() > 0)
            {
                var btcADb = BitcoinAccount.GetBitcoin();
                if (btcADb != null)
                {
                    foreach (var btcAccount in btcAccounts)
                    {
                        btcAccount.Balance = 0.0M;
                        btcADb.UpdateSafe(btcAccount);
                    }
                }
            }

            _ = Bitcoin.AccountCheck();

            Globals.LastRanBTCReset = DateTime.Now;

            return JsonConvert.SerializeObject(new { Success = true, Message = $"Bitcoin accounts reset." });
        }

        /// <summary>
        /// Get address UTXO List
        /// </summary>
        /// <returns></returns>
        [HttpGet("GetAddressUTXOList/{address}")]
        public async Task<string> GetAddressUTXOList(string address)
        {
            if (address == null)
            {
                return JsonConvert.SerializeObject(new { Success = false, Message = $"address cannot be null." });
            }

            var utxoList = BitcoinUTXO.GetUTXOs(address);

            if (utxoList == null)
                return JsonConvert.SerializeObject(new { Success = true, Message = $"No UTXOs Found For this Address." });

            if(utxoList.Count == 0)
                return JsonConvert.SerializeObject(new { Success = true, Message = $"No UTXOs Found For this Address." });


            return JsonConvert.SerializeObject(new { Success = true, Message = $"UTXOs Found For this Address.", UTXOs = utxoList });
        }

        /// <summary>
        /// Get address send TX List
        /// </summary>
        /// <returns></returns>
        [HttpGet("GetAddressTXList/{address}")]
        public async Task<string> GetAddressTXList(string address)
        {
            if (address == null)
            {
                return JsonConvert.SerializeObject(new { Success = false, Message = $"address cannot be null." });
            }

            var txList = BitcoinTransaction.GetTXs(address);

            if (txList?.Count() == 0)
                return JsonConvert.SerializeObject(new { Success = true, Message = $"No TXs Found For this Address." });

            return JsonConvert.SerializeObject(new { Success = true, Message = $"TXs Found For this Address.", TXs = txList });
        }

        /// <summary>
        /// Gets TX List with option to includeTokens = true
        /// </summary>
        /// <returns></returns>
        [HttpGet("GetBitcoinTXList/{includeTokens?}")]
        public async Task<string> GetBitcoinTXList(bool? includeTokens)
        {
            // This answer has always returned the full transaction list.
            var btcList = BitcoinTransaction.GetAllTXs();

            if (btcList?.Count() == 0)
                return JsonConvert.SerializeObject(new { Success = true, Message = $"No TXs Found." });

            return JsonConvert.SerializeObject(new { Success = true, Message = $"TXs Found.", TXs = btcList });
        }

        /// <summary>
        /// Gets the last time the accounts were synced
        /// </summary>
        /// <returns></returns>
        [HttpGet("GetLastAccounySync")]
        public async Task<string> GetLastAccounySync()
        {
            var nextCheckTime = Globals.BTCAccountLastCheckedDate.AddMinutes(4);
            return JsonConvert.SerializeObject(new { Success = true, Message = $"Sync Times", LastChecked = Globals.BTCAccountLastCheckedDate, NextCheck = nextCheckTime });
        }

        /// <summary>
        /// Gets the electrumx communication stuff
        /// </summary>
        /// <returns></returns>
        [HttpGet("GetElectrumXState")]
        public async Task<string> GetElectrumXState()
        {
            return JsonConvert.SerializeObject(new { Success = true, Message = $"", LastCommunication = Globals.ElectrumXLastCommunication, IsConnected = Globals.ElectrumXConnected });
        }

        /// <summary>
        /// Send a transaction. Specify from, to, and amount
        /// </summary>
        /// <param name="faddr"></param>
        /// <param name="taddr"></param>
        /// <param name="amt"></param>
        /// <param name="feeRate"></param>
        /// <param name="overrideInternalSend"></param>
        /// <returns></returns>
        [HttpGet("SendTransaction/{faddr}/{taddr}/{amt}/{feeRate}/{overrideInternalSend?}")]
        public async Task<string> SendTransaction(string faddr, string taddr, decimal amt, int feeRate, bool overrideInternalSend = false)
        {
            var result = await TransactionService.SendTransaction(faddr, taddr, amt, feeRate, overrideInternalSend);

            return JsonConvert.SerializeObject(new { Success = result.Item1, Message = result.Item2 }); ;
        }

        /// <summary>
        /// Calcs fee for transaction
        /// </summary>
        /// <param name="faddr"></param>
        /// <param name="taddr"></param>
        /// <param name="amt"></param>
        /// <param name="feeRate"></param>
        /// <returns></returns>
        [HttpGet("CalculateFee/{faddr}/{taddr}/{amt}/{feeRate}")]
        public async Task<string> CalculateFee(string faddr, string taddr, decimal amt, int feeRate)
        {
            var result = await TransactionService.CalcuateFee(faddr, taddr, amt, feeRate);

            if (!result.Item1)
                return JsonConvert.SerializeObject(new { Success = result.Item1, Message = $"{result.Item2}", Fee = "0.0" }); 

            return JsonConvert.SerializeObject(new { Success = result.Item1, Message = "Fee Calculated", Fee = result.Item2 });
        }

        /// <summary>
        /// Create an BTC ADNR and associate it to address
        /// </summary>
        /// <param name="address"></param>
        /// <param name="btcAddress"></param>
        /// <param name="name"></param>
        /// <returns></returns>
        [HttpGet("CreateAdnr/{address}/{btcAddress}/{name}")]
        public async Task<string> CreateAdnr(string address, string btcAddress, string name)
        {
            string output = "";

            try
            {
                var wallet = AccountData.GetSingleAccount(address);
                if (wallet != null)
                {
                    var addressFrom = wallet.Address;
                    var adnr = BitcoinAdnr.GetBitcoinAdnr();
                    if (adnr != null)
                    {
                        var adnrAddressCheck = adnr.FindOne(x => x.BTCAddress == btcAddress);
                        if (adnrAddressCheck != null)
                        {
                            output = JsonConvert.SerializeObject(new { Success = false, Message = $"This address already has a DNR associated with it: {adnrAddressCheck.Name}" });
                            return output;
                        }

                        if (!string.IsNullOrWhiteSpace(name))
                        {
                            name = name.ToLower();

                            var limit = Globals.ADNRLimit;

                            if (name.Length > limit)
                            {
                                output = JsonConvert.SerializeObject(new { Success = false, Message = "A DNR may only be a max of 65 characters" });
                                return output;
                            }

                            var nameCharCheck = Regex.IsMatch(name, @"^[a-zA-Z0-9]+$");
                            if (!nameCharCheck)
                            {
                                output = JsonConvert.SerializeObject(new { Success = false, Message = "A DNR may only contain letters and numbers." });
                                return output;
                            }
                            else
                            {
                                var nameRBX = name.ToLower() + ".btc";
                                var nameCheck = adnr.FindOne(x => x.Name == nameRBX);
                                if (nameCheck == null)
                                {
                                    var result = await BitcoinAdnr.CreateAdnrTx(address, name, btcAddress);
                                    if (result.Item1 != null)
                                    {
                                        output = JsonConvert.SerializeObject(new { Success = true, Message = $"Transaction has been broadcasted.", Hash = result.Item1.Hash });
                                    }
                                    else
                                    {
                                        output = JsonConvert.SerializeObject(new { Success = false, Message = $"Transaction failed to broadcast. Error: {result.Item2}" });
                                    }
                                }
                                else
                                {
                                    output = JsonConvert.SerializeObject(new { Success = false, Message = $"This name already has a DNR associated with it: {nameCheck.Name}" });
                                    return output;
                                }
                            }

                        }
                        else
                        {
                            output = JsonConvert.SerializeObject(new { Success = false, Message = $"Name was empty." });
                        }
                    }
                }
                else
                {
                    output = JsonConvert.SerializeObject(new { Success = false, Message = $"Account with address: {address} was not found." });
                    return output;
                }
            }
            catch (Exception ex)
            {
                output = JsonConvert.SerializeObject(new { Success = false, Message = $"Unknown Error: {ApiErrorText.For(ex)}" });
            }

            return output;
        }

        /// <summary>
        /// Sign, as the receiver, that a BTC name may be transferred to one of this wallet's Bitcoin addresses for a VFX owner.
        /// Give the Message and Signature to the sender for TransferAdnr.
        /// </summary>
        /// <param name="btcAddress">This wallet's Bitcoin address that will receive the name</param>
        /// <param name="name">The name, with or without .btc</param>
        /// <param name="newOwner">The VFX address that will own the name</param>
        /// <returns></returns>
        [HttpGet("SignAdnrTransferAcceptance/{btcAddress}/{name}/{newOwner}")]
        public async Task<string> SignAdnrTransferAcceptance(string btcAddress, string name, string newOwner)
        {
            try
            {
                if (!AddressValidateUtility.ValidateAddress(newOwner))
                    return JsonConvert.SerializeObject(new { Success = false, Message = "New owner is not a valid VFX address." });

                var result = BitcoinAdnr.SignTransferAcceptance(btcAddress, name, newOwner);
                if (result.Error != null)
                    return JsonConvert.SerializeObject(new { Success = false, Message = result.Error });

                return JsonConvert.SerializeObject(new { Success = true, Message = "Signed.", BTCToMessage = result.Message, BTCToSignature = result.Signature });
            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { Success = false, Message = $"Unknown Error: {ApiErrorText.For(ex)}" });
            }
        }

        /// <summary>
        /// Transfer ADNR from one address to another
        /// </summary>
        /// <param name="toAddress"></param>
        /// <param name="btcFromAddress"></param>
        /// <param name="btcToAddress"></param>
        /// <param name="btcToMessage">The receiver's acceptance message (from SignAdnrTransferAcceptance). Not needed when btcToAddress's key is in this wallet.</param>
        /// <param name="btcToSignature">The receiver's acceptance signature over btcToMessage.</param>
        /// <returns></returns>
        [HttpGet("TransferAdnr/{toAddress}/{btcFromAddress}/{btcToAddress}")]
        public async Task<string> TransferAdnr(string toAddress, string btcFromAddress, string btcToAddress,
            [FromQuery] string? btcToMessage = null, [FromQuery] string? btcToSignature = null)
        {
            string output = "";

            try
            {
                var adnr = BitcoinAdnr.GetBitcoinAdnr();
                if (adnr != null)
                {
                    var adnrCheck = adnr.FindOne(x => x.BTCAddress == btcFromAddress);
                    if (adnrCheck == null)
                    {
                        output = JsonConvert.SerializeObject(new { Success = false, Message = $"This address does not have a DNR associated with it." });
                        return output;
                    }
                    var wallet = AccountData.GetSingleAccount(adnrCheck.RBXAddress);
                    if (wallet == null)
                    {
                        output = JsonConvert.SerializeObject(new { Success = false, Message = $"Account with address: {adnrCheck.RBXAddress} was not found." });
                        return output;
                    }
                    var addressFrom = wallet.Address;
                    if (!string.IsNullOrWhiteSpace(toAddress))
                    {
                        var addrVerify = AddressValidateUtility.ValidateAddress(toAddress);
                        if (addrVerify == true)
                        {
                            var toAddrAdnr = adnr.FindOne(x => x.BTCAddress == btcToAddress);
                            if (toAddrAdnr == null)
                            {
                                var result = await BitcoinAdnr.TransferAdnrTx(addressFrom, toAddress, btcToAddress, btcFromAddress, btcToMessage, btcToSignature);
                                if (result.Item1 != null)
                                {
                                    output = JsonConvert.SerializeObject(new { Success = true, Message = $"Transaction has been broadcasted.", Hash = result.Item1.Hash });
                                }
                                else
                                {
                                    output = JsonConvert.SerializeObject(new { Success = false, Message = $"Transaction failed to broadcast. Error: {result.Item2}" });
                                }
                            }
                            else
                            {
                                output = JsonConvert.SerializeObject(new { Success = false, Message = $"To Address already has adnr associated to it." });
                            }
                        }
                        else
                        {
                            output = JsonConvert.SerializeObject(new { Success = false, Message = $"To Address is not a valid VFX address." });
                        }

                    }
                    else
                    {
                        output = JsonConvert.SerializeObject(new { Success = false, Message = $"Name was empty." });
                    }
                }
            }
            catch (Exception ex)
            {
                output = JsonConvert.SerializeObject(new { Success = false, Message = $"Unknown Error: {ApiErrorText.For(ex)}" });
            }

            return output;
        }

        /// <summary>
        /// Permanently remove ADNR from address.
        /// </summary>
        /// <param name="btcFromAddress"></param>
        /// <returns></returns>
        [HttpGet("DeleteAdnr/{btcFromAddress}")]
        public async Task<string> DeleteAdnr(string btcFromAddress)
        {
            string output = "";

            try
            {
                
                var adnr = BitcoinAdnr.GetBitcoinAdnr();
                if (adnr != null)
                {
                    var adnrCheck = adnr.FindOne(x => x.BTCAddress == btcFromAddress);
                    if (adnrCheck == null)
                    {
                        output = JsonConvert.SerializeObject(new { Success = false, Message = $"This address does not have a DNR associated with it: {adnrCheck.Name}" });
                        return output;
                    }
                    var wallet = AccountData.GetSingleAccount(adnrCheck.RBXAddress);
                    if (wallet == null)
                    {
                        output = JsonConvert.SerializeObject(new { Success = false, Message = $"Account with address: {adnrCheck.RBXAddress} was not found." });
                        return output;
                    }
                    var addressFrom = wallet.Address;
                    var result = await BitcoinAdnr.DeleteAdnrTx(addressFrom, btcFromAddress);
                    if (result.Item1 != null)
                    {
                        output = JsonConvert.SerializeObject(new { Success = true, Message = $"Transaction has been broadcasted.", Hash = result.Item1.Hash });
                    }
                    else
                    {
                        output = JsonConvert.SerializeObject(new { Success = false, Message = $"Transaction failed to broadcast. Error: {result.Item2}" });
                    }
                }
                
            }
            catch (Exception ex)
            {
                output = JsonConvert.SerializeObject(new { Success = false, Message = $"Unknown Error: {ApiErrorText.For(ex)}" });
            }

            return output;
        }

        /// <summary>
        /// Tokenize Bitcoin
        /// </summary>
        /// <returns></returns>
        [HttpPost("TokenizeBitcoin")]
        [ProducesResponseType(typeof(SwaggerResponse), StatusCodes.Status200OK)]
        public async Task<string> TokenizeBitcoin([FromBody] BTCTokenizePayload jsonData)
        {
            try
            {
                if (jsonData == null)
                    return JsonConvert.SerializeObject(new { Success = false, Message = $"Payload body was null" });

                var payload = jsonData;

                if(payload == null)
                    return JsonConvert.SerializeObject(new { Success = false, Message = $"Failed to deserialize payload" });

                var scUID = Guid.NewGuid().ToString().Replace("-", "") + ":" + TimeUtil.GetTime().ToString();

                var tokenizationDetails = await ArbiterService.GetTokenizationDetails(payload.RBXAddress, scUID);

                if(tokenizationDetails.Item1 == "FAIL")
                    return JsonConvert.SerializeObject(new { Success = false, Message = tokenizationDetails.Item2 });

                var scMain = await TokenizationService.CreateTokenizationScMain(payload.RBXAddress, payload.FileLocation, 
                    tokenizationDetails.Item1, tokenizationDetails.Item2, payload.Name, payload.Description);

                if (scMain == null)
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Failed to generate vBTC token. Please check logs for more." });

                var featureList = payload.Features;
                if (featureList?.Count() > 0)
                {
                    var nonMultiAssetFeatures = featureList.Where(x => x.FeatureName != FeatureName.MultiAsset).ToList();
                    if (nonMultiAssetFeatures.Any())
                        return JsonConvert.SerializeObject(new { Success = false, Message = "vBTC Tokens may only contain multi-asset features." });

                    if(scMain.Features != null)
                    {
                        scMain.Features.AddRange(payload.Features);
                    }
                    
                }

                scMain.SmartContractUID = scUID; //premade scuid

                var createSC = await TokenizationService.CreateTokenizationSmartContract(scMain);

                if (!createSC.Item1)
                    return JsonConvert.SerializeObject(new { Success = false, Message = "Failed to write vBTC token contract. Please check logs for more." });

                var publishSc = await TokenizationService.MintSmartContract(createSC.Item2, true, TransactionType.TKNZ_MINT);

                if(!publishSc.Item1)
                    return JsonConvert.SerializeObject(new { Success = false, Message = $"Failed To Produce a Valid TX. Reason: {publishSc.Item2}" });

                return JsonConvert.SerializeObject(new { Success = true, Message = "Transaction Success!", Hash = publishSc.Item2 });

            }
            catch(Exception ex)
            {
                return JsonConvert.SerializeObject(new { Success = false, Message = $"Unknown Error: Message: {ApiErrorText.For(ex)}" });
            }
        }

        [HttpGet("GetTokenizationDetails/{vfxAddress}")]
        public async Task<string> GetTokenizationDetails(string vfxAddress)
        {
            try
            {
                var scUID = Guid.NewGuid().ToString().Replace("-", "") + ":" + TimeUtil.GetTime().ToString();

                var tokenizationDetails = await ArbiterService.GetTokenizationDetails(vfxAddress, scUID);

                if (tokenizationDetails.Item1 == "FAIL")
                    return JsonConvert.SerializeObject(new { Success = false, Message = tokenizationDetails.Item2 });

                return JsonConvert.SerializeObject(new { Success = true, Message = "Success", SmartContractUID = scUID, DepositAddress = tokenizationDetails.Item1, ProofJson = tokenizationDetails.Item2.ToBase64() });

            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { Success = false, Message = $"Unknown Error: Message: {ApiErrorText.For(ex)}" });
            }
        }

        /// <summary>
        /// Get Tokenized BTC List
        /// </summary>
        /// <returns></returns>
        [HttpGet("GetTokenizedBTCList")]
        public async Task GetTokenizedBTCList([FromQuery] long? after = null)
        {
            // Older wallets expect every record under TokenizedList.Result in one answer.
            var records = TokenizedBitcoin.GetDb();
            long? next = null;
            var ids = after.HasValue
                ? VerifiedXCore.Data.WalletRecordPage.Ids(records, after.Value, out next)
                : VerifiedXCore.Data.WalletRecordPage.ScanIds(records);
            if (next != null) Response.Headers["X-Next"] = next.ToString();
            var rows = ids.Any() ? TokenizedBitcoin.DisplayRecords(ids) : null;
            Response.ContentType = "text/plain; charset=utf-8";
            await System.Text.Json.JsonSerializer.SerializeAsync(Response.Body,
                new { Success = true, Message = "If no tokenized elements TokenizedList will be 'NULL'", TokenizedList = Task.FromResult(rows) },
                cancellationToken: HttpContext.RequestAborted);
        }

        /// <summary>
        /// Get Tokenized BTC List
        /// </summary>
        /// <returns></returns>
        [HttpGet("ReplaceByFee/{txid}/{feeRate}/{allowHighFee?}")]
        public async Task<string> ReplaceByFee(string txid, int feeRate, bool allowHighFee = false)
        {
            if(string.IsNullOrEmpty(txid) || feeRate == 0)
                return JsonConvert.SerializeObject(new { Success = false, Message = "Incorrect URL parameters" });

            // VX-18: unlock check, fee-rate bound and total-fee bound are enforced in the service.
            var result = await TransactionService.ReplaceByFeeTransaction(txid, feeRate, allowHighFee);

            return result;
        }

        /// <summary>
        /// Broadcast transaction with hex
        /// </summary>
        /// <returns></returns>
        [HttpGet("Broadcast/{txHash}")]
        public async Task<string> Broadcast(string txHash)
        {
            var btcTran = NBitcoin.Transaction.Parse(txHash, Globals.BTCNetwork);

            if (btcTran == null)
                return JsonConvert.SerializeObject(new { Success = false, Message = "TX found, but failed to parse tx from hex signature." });

            _ = BroadcastService.BroadcastTx(btcTran);

            return JsonConvert.SerializeObject(new { Success = true, Message = "Broadcasting Transaction Again."});
        }

        /// <summary>
        /// Gets BTC Sync Status
        /// </summary>
        /// <returns></returns>
        [HttpGet("SyncStatus")]
        public async Task<string> SyncStatus()
        {
            return JsonConvert.SerializeObject(new { Success = true, Message = "", BTCSyncing = Globals.BTCSyncing });
        }

        /// <summary>
        /// Rebroadcast transaction
        /// </summary>
        /// <returns></returns>
        [HttpGet("Rebroadcast/{txid}")]
        public async Task<string> Rebroadcast(string txid)
        {
            if (string.IsNullOrEmpty(txid))
                return JsonConvert.SerializeObject(new { Success = false, Message = "Incorrect URL parameters" });

            var btcTransaction = await BitcoinTransaction.GetTX(txid);

            if(btcTransaction == null)
                return JsonConvert.SerializeObject(new { Success = false, Message = "Could not find transaction locally." });

            if(btcTransaction.Signature == null)
                return JsonConvert.SerializeObject(new { Success = false, Message = "Local TX found, but signed transaction missing." });

            var btcTran = NBitcoin.Transaction.Parse(btcTransaction.Signature, Globals.BTCNetwork);

            if(btcTran == null)
                return JsonConvert.SerializeObject(new { Success = false, Message = "Local TX found, but failed to parse tx from hex signature." });

            _ = BroadcastService.BroadcastTx(btcTran);

            return JsonConvert.SerializeObject(new { Success = true, Message = "Broadcasting Transaction Again.", btcTransaction.Hash });
        }

        /// <summary>
        /// Transfer amount to VFX
        /// </summary>
        /// <returns></returns>
        [HttpPost("TransferCoin")]
        [ProducesResponseType(typeof(SwaggerResponse), StatusCodes.Status200OK)]
        public async Task<string> TransferCoin([FromBody] BTCTokenizeTransaction jsonData)
        {
            try
            {
                var result = await TokenizationService.TransferCoin(jsonData);
                return result;

            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {ApiErrorText.For(ex)}" });
            }
        }

        /// <summary>
        /// Transfer amount to VFX
        /// </summary>
        /// <returns></returns>
        [HttpPost("TransferCoinMulti")]
        [ProducesResponseType(typeof(SwaggerResponse), StatusCodes.Status200OK)]
        public async Task<string> TransferCoinMulti([FromBody] BTCTokenizeTransactionMulti jsonData)
        {
            try
            {
                //TODO:
                var result = await TokenizationService.TransferCoinMulti(jsonData);
                return result;

            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {ApiErrorText.For(ex)}" });
            }
        }

        /// <summary>
        /// Transfers ownership of the vBTC token
        /// </summary>
        /// <param name="scUID"></param>
        /// <param name="toAddress"></param>
        /// <param name="backupURL"></param>
        /// <returns></returns>
        [HttpGet]
        [Route("TransferOwnership/{scUID}/{toAddress}")]
        [Route("TransferOwnership/{scUID}/{toAddress}/{**backupURL}")]
        [ProducesResponseType(typeof(SwaggerResponse), StatusCodes.Status200OK)]
        public async Task<string> TransferOwnership(string scUID, string toAddress, string? backupURL = "")
        {
            try
            {
                var result = await TokenizationService.TransferOwnership(scUID, toAddress, backupURL);
                return result;

            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {ApiErrorText.For(ex)}" });
            }
        }

        /// <summary>
        /// Withdrawal to BTC address
        /// </summary>
        /// <returns></returns>
        [HttpPost("WithdrawalCoin")]
        [ProducesResponseType(typeof(SwaggerResponse), StatusCodes.Status200OK)]
        public async Task<string> WithdrawalCoin([FromBody] BTCTokenizeTransaction jsonData)
        {
            try
            {
                if(jsonData == null)
                    return JsonConvert.SerializeObject(new { Success = false, Message = $"BTCTokenizeTransaction data was null" });

                if(string.IsNullOrEmpty(jsonData.FromAddress))
                    return JsonConvert.SerializeObject(new { Success = false, Message = $"VFX From address cannot be null here." });

                var result = await TokenizationService.WithdrawalCoin(jsonData.FromAddress, jsonData.ToAddress, jsonData.SCUID, jsonData.Amount, jsonData.ChosenFeeRate);
                return result;
            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {ApiErrorText.For(ex)}" });
            }
        }



        /// <summary>
        /// Withdrawal to BTC address
        /// </summary>
        /// <returns></returns>
        [HttpPost("WithdrawalCoinRawTX")]
        [ProducesResponseType(typeof(SwaggerResponse), StatusCodes.Status200OK)]
        public async Task<string> WithdWithdrawalCoinRawTXrawalCoin([FromBody] BTCTokenizeWithdrawalRaw jsonData)
        {
            try
            {
                if (jsonData == null)
                    return JsonConvert.SerializeObject(new { Success = false, Message = $"BTCTokenizeWithdrawalRaw data was null" });

                if (string.IsNullOrEmpty(jsonData.VFXAddress))
                    return JsonConvert.SerializeObject(new { Success = false, Message = $"VFX From address cannot be null here." });

                var result = await TokenizationService.WithdrawalCoin(
                    jsonData.VFXAddress, 
                    jsonData.BTCToAddress, 
                    jsonData.SmartContractUID, 
                    jsonData.Amount, 
                    jsonData.Timestamp, 
                    jsonData.UniqueId, 
                    jsonData.VFXSignature,
                    jsonData.IsTest,
                    jsonData.ChosenFeeRate);
                return result;
            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {ApiErrorText.For(ex)}" });
            }
        }

        /// <summary>
        /// Get vbtc balance
        /// </summary>
        /// <param name="address"></param>
        /// <param name="scUID"></param>
        /// <returns></returns>
        [HttpGet("GetvBTCBalance/{address}/{scUID}")]
        [ProducesResponseType(typeof(SwaggerResponse), StatusCodes.Status200OK)]
        public async Task<string> GetvBTCBalance(string address, string scUID)
        {
            try
            {
                var scState = SmartContractStateTrei.GetSmartContractState(scUID);

                // VX-24: the result was computed and discarded (no return), so execution fell through to
                // scState.OwnerAddress and threw NullReferenceException on every unknown scUID.
                if (scState == null)
                    return JsonConvert.SerializeObject(new { Success = false, Message = $"SC State Missing: {scUID}" });

                bool isOwner = false;
                if (address == scState.OwnerAddress)
                {
                    isOwner = true;
                }

                if (!isOwner)
                {
                    if (VerifiedXCore.Bitcoin.Attestation.VaultLedgerStore.HasLedger(scState))
                    {
                        if (VerifiedXCore.Bitcoin.Attestation.VaultLedgerStore.Names(scState, address) && !isOwner)
                        {
                            var balance = VerifiedXCore.Bitcoin.Attestation.VaultLedgerStore.Balance(scState, address);
                            return JsonConvert.SerializeObject(new { Success = true, Message = "", Balance = balance });
                        }
                    }
                    return JsonConvert.SerializeObject(new { Success = true, Message = "", Balance = 0.0M });
                }
                else
                {
                    var sc = SmartContractMain.SmartContractData.GetSmartContract(scUID);

                    if (sc == null || sc.TextsOnChain) // a copy whose texts are not whole: the chain's
                    {
                        var scMain = SmartContractMain.ReadStored(scState);

                        if (scMain == null)
                            return JsonConvert.SerializeObject(new { Success = false, Message = $"Failed to generate Smart Contract Data: {scUID}" });

                        sc = scMain;
                    }

                    if (sc == null)
                        return JsonConvert.SerializeObject(new { Success = false, Message = $"Failed to find Smart Contract Data: {scUID}" });

                    if (sc.Features == null)
                        return JsonConvert.SerializeObject(new { Success = false, Message = $"Contract has no features: {scUID}" });

                    var tknzFeature = sc.Features.Where(x => x.FeatureName == FeatureName.Tokenization).Select(x => x.FeatureFeatures).FirstOrDefault();

                    if (tknzFeature == null)
                        return JsonConvert.SerializeObject(new { Success = false, Message = $"Contract missing a tokenization feature: {scUID}" });

                    var tknz = (TokenizationFeature)tknzFeature;

                    if (tknz == null)
                        return JsonConvert.SerializeObject(new { Success = false, Message = $"Token feature error: {scUID}" });

                    var client = await Bitcoin.ElectrumXClient();

                    if(client == null)
                        return JsonConvert.SerializeObject(new { Success = false, Message = $"Could not connect to bitcoin network. Please ensure you are not blocking connections to the BTC Network." });

                    var btcChainBalance = await client.GetBalance(tknz.DepositAddress, false);

                    if(btcChainBalance == null)
                        return JsonConvert.SerializeObject(new { Success = true, Message = "", Balance = 0.0M });

                    var btcConfirmedBalance = btcChainBalance.Confirmed / 100_000_000M;

                    if (VerifiedXCore.Bitcoin.Attestation.VaultLedgerStore.HasLedger(scState))
                    {
                        if (VerifiedXCore.Bitcoin.Attestation.VaultLedgerStore.Names(scState, address))
                        {
                            var balance = btcConfirmedBalance + VerifiedXCore.Bitcoin.Attestation.VaultLedgerStore.Balance(scState, address);
                            return JsonConvert.SerializeObject(new { Success = true, Message = "", Balance = balance });
                        }
                        else
                        {
                            return JsonConvert.SerializeObject(new { Success = true, Message = "", Balance = btcConfirmedBalance });
                        }
                    }
                    else
                    {
                        return JsonConvert.SerializeObject(new { Success = true, Message = "", Balance = btcConfirmedBalance });
                    }
                }
            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {ApiErrorText.For(ex)}" });
            }
        }

        /// <summary>
        /// Get ALL vbtc balances and Contract IDs. One answer goes over as many contracts as it can in a set time: when more are left it says
        /// Complete = false, and the same call with after = its Next goes on from there (TotalBalance is that of the contracts it lists).
        /// </summary>
        /// <param name="address"></param>
        /// <param name="after">Optional: the Next of the answer before</param>
        /// <returns></returns>
        [HttpGet("GetAllvBTCBalances/{address}")]
        [ProducesResponseType(typeof(SwaggerResponse), StatusCodes.Status200OK)]
        public async Task<string> GetvBTCBalance(string address, [FromQuery] long after = 0)
        {
            var share = VerifiedXCore.Bitcoin.Services.VBTCChainView.PassShare.OfItsVaults(inParts: true);
            var last = after;
            long? next = null;
            decimal totalBalance = 0.0M;
            var (contractBalanceList, held) = (new List<object>(), new List<object>()); // the address's own come first
            var processedContractUIDs = new HashSet<string>(); // Track processed contracts

            Client? client = null;

            foreach (var (id, scState) in SmartContractStateTrei.GetvBTCSmartContracts(address, after))
            {
                if (!share.Another()) { next = last; break; }
                last = id;
                if (scState == null) continue;

                client ??= await share.NotCounting(Bitcoin.ElectrumXClient());

                if(client == null)
                    return JsonConvert.SerializeObject(new { Success = false, Message = $"Could not connect to bitcoin network. Please ensure you are not blocking connections to the BTC Network.", TotalBalance = 0.0M, SmartContractList = new List<object>() });

                try
                {
                    string scUID = scState.SmartContractUID;

                    if (processedContractUIDs.Contains(scUID))
                        continue;

                    // Mark as processed
                    processedContractUIDs.Add(scUID);

                    bool isOwner = address == scState.OwnerAddress;
                    decimal balance = 0.0M;

                    // Calculate balance from transactions
                    if (VerifiedXCore.Bitcoin.Attestation.VaultLedgerStore.HasLedger(scState))
                    {
                        var transactions = VerifiedXCore.Bitcoin.Attestation.VaultLedgerStore.RowsNaming(scState, address);

                        if (transactions.Any())
                        {
                            // Sum transactions (positive for receiving, negative for sending)
                            balance = transactions.Sum(x => x.Amount);
                        }

                        if (isOwner)
                        {
                            var sc = SmartContractMain.SmartContractData.GetSmartContract(scUID);
                            if (sc == null || sc.TextsOnChain) // a copy whose texts are not whole: the chain's
                            {
                                sc = SmartContractMain.ReadStored(scState);
                            }

                            if (sc != null && sc.Features != null)
                            {
                                var tknzFeature = sc.Features
                                    .Where(x => x.FeatureName == FeatureName.Tokenization)
                                    .Select(x => x.FeatureFeatures)
                                    .FirstOrDefault();

                                if (tknzFeature != null && tknzFeature is TokenizationFeature tknz)
                                {
                                    if (client != null)
                                    {
                                        var btcChainBalance = await share.NotCounting(client.GetBalance(tknz.DepositAddress, false));
                                        if (btcChainBalance != null)
                                        {
                                            balance += btcChainBalance.Confirmed / 100_000_000M;
                                        }
                                    }
                                }
                            }
                        }

                        totalBalance += balance;
                        (isOwner ? contractBalanceList : held).Add(new
                        {
                            SmartContractUID = scUID,
                            Balance = balance,
                            IsOwner = isOwner
                        });
                    }
                }
                catch(Exception ex)
                {
                    (address == scState.OwnerAddress ? contractBalanceList : held).Add(new
                    {
                        SmartContractUID = scState.SmartContractUID,
                        Balance = 0.0M,
                        Error = ApiErrorText.For(ex)
                    });
                }
            }

            return JsonConvert.SerializeObject(new
            {
                Success = true,
                Message = next == null ? "" : $"There are more: ask again with after={next}",
                TotalBalance = totalBalance,
                SmartContractList = contractBalanceList.Concat(held),
                Complete = next == null,
                Next = next
            });
        }

        /// <summary>
        /// Get base vBTC image
        /// </summary>
        /// <returns></returns>
        [HttpGet("GetDefaultImageBase")]
        [ProducesResponseType(typeof(SwaggerResponse), StatusCodes.Status200OK)]
        public async Task<string> GetDefaultImageBase()
        {
            try
            {
                var defaultImageLocation = NFTAssetFileUtility.GetvBTCDefaultLogoLocation();

                if(System.IO.File.Exists(defaultImageLocation))
                {
                    byte[] imageBytes = System.IO.File.ReadAllBytes(defaultImageLocation);
                    var imageBase = imageBytes.ToBase64();

                    return JsonConvert.SerializeObject(new { Success = true, 
                        Message = $"Success", 
                        EncodingFormat = "base64", 
                        ImageExtension = "png", 
                        ImageName = "defaultvBTC.png",
                        ImageBase = imageBase });
                }
                else
                {
                    return JsonConvert.SerializeObject(new { Success = false, Message = $"Could not find file in: {defaultImageLocation}" });
                }

            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { Success = false, Message = $"Error: {ApiErrorText.For(ex)}" });
            }
        }
    }
}
