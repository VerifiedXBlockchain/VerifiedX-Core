using Newtonsoft.Json;
using VerifiedXCore.Data;
using VerifiedXCore.EllipticCurve;
using VerifiedXCore.Models;
using VerifiedXCore.P2P;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using System.Globalization;
using System.Numerics;

namespace VerifiedXCore.Bitcoin.Models
{
    public class BitcoinAdnr
    {
        #region Variables
        public long Id { get; set; }
        public string BTCAddress { get; set; }
        public string RBXAddress { get; set; }
        public string Name { get; set; }
        public string TxHash { get; set; }
        public long Timestamp { get; set; }

        #endregion

        #region GetBitcoinAdnr DB
        public static LiteDB.ILiteCollection<BitcoinAdnr>? GetBitcoinAdnr()
        {
            try
            {
                var adnr = DbContext.DB_DNR.GetCollection<BitcoinAdnr>(DbContext.RSRV_BITCOIN_ADNR);
                return adnr;
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError(ex.ToString(), "Adnr.GetAdnr()");
                return null;
            }

        }

        #endregion

        #region GetAddress(string name)
        public static (bool, string) GetAddress(string name)
        {
            bool result = false;
            string strResult = "";

            var adnr = GetBitcoinAdnr();
            var adnrExist = adnr.FindOne(x => x.Name == name.ToLower());
            if (adnrExist != null)
            {
                strResult = adnrExist.BTCAddress;
                result = true;
            }

            return (result, strResult);
        }
        #endregion

        #region GetAdnr(string addr)
        public static string? GetAdnr(string addr)
        {
            string? strResult = null;

            var adnr = GetBitcoinAdnr();
            if (adnr != null)
            {
                var adnrExist = adnr.FindOne(x => x.BTCAddress == addr);
                if (adnrExist != null)
                {
                    strResult = adnrExist.Name;
                }
            }
            return strResult;
        }
        #endregion

        #region SaveAdnr(Adnr adnrData)
        public static string SaveAdnr(BitcoinAdnr adnrData)
        {
            var adnr = GetBitcoinAdnr();
            if (adnr == null)
            {
                ErrorLogUtility.LogError("GetAdnr() returned a null value.", "Adnr.GetAdnr()");
            }
            else
            {
                var adnrRecData = adnr.FindOne(x => x.Name == adnrData.Name || x.BTCAddress == adnrData.BTCAddress);
                if (adnrRecData != null)
                {
                    return "Record Already Exist or Address is already associated with adnr.";
                }
                else
                {
                    adnrData.Name = adnrData.Name.ToLower();//save as a lower so when we query later
                    adnr.InsertSafe(adnrData);
                }
            }

            return "Error Saving ADNR";

        }
        #endregion

        #region DeleteAdnr(string address)
        public static void DeleteAdnr(string address)
        {
            var adnr = GetBitcoinAdnr();
            if (adnr == null)
            {
                ErrorLogUtility.LogError("GetAdnr() returned a null value.", "Adnr.GetAdnr()");
            }
            else
            {
                adnr.DeleteManySafe(x => x.BTCAddress == address);
            }
        }

        /// <summary>Deletes only the name <paramref name="owner"/> holds on <paramref name="address"/>.</summary>
        public static void DeleteAdnr(string address, string owner)
        {
            var adnr = GetBitcoinAdnr();
            if (adnr == null)
                ErrorLogUtility.LogError("GetAdnr() returned a null value.", "Adnr.GetAdnr()");
            else
                adnr.DeleteManySafe(x => x.BTCAddress == address && x.RBXAddress == owner);
        }
        #endregion

        #region BTCCreateAdnrTx(string address, string name, string btcAddress)
        public static async Task<(Transaction?, string)> CreateAdnrTx(string vfxAddress, string name, string btcAddress)
        {
            Transaction? adnrTx = null;

            var account = AccountData.GetSingleAccount(vfxAddress);
            if (account == null)
            {
                ErrorLogUtility.LogError($"VFX Address is not found for : {vfxAddress}", "BitcoinAdnr.CreateAdnrTx()");
                return (null, $"VFX Address is not found for : {vfxAddress}");
            }

            if(name.ToLower().Contains(".btc"))
                return (null, $"Name may not contain network suffix '.btc'!");

            var txData = "";
            var timestamp = TimeUtil.GetTime();

            BigInteger b1 = BigInteger.Parse(account.GetKey, NumberStyles.AllowHexSpecifier);//converts hex private key into big int.
            PrivateKey privateKey = new PrivateKey("secp256k1", b1);

            var btcAccount = BitcoinAccount.GetBitcoinAccount(btcAddress);
            if(btcAccount == null)
            {
                ErrorLogUtility.LogError($"BTC Address is not found for : {btcAddress}", "BitcoinAdnr.CreateAdnrTx()");
                return (null, $"BTC Address is not found for : {btcAddress}");
            }

            string btcSigMessage = Globals.LastBlock.Height + 1 >= Globals.BtcNameSignerOwnsAddressHeight
                ? Services.BtcNameSignatures.Message(TimeUtil.GetTime(), vfxAddress, name)
                : TimeUtil.GetTime().ToString();
            // VX-13: sealed keys are available only while the wallet is unlocked.
            var btcKeyHex = Services.BitcoinKeystore.GetPrivateKeyHex(btcAccount);
            if (string.IsNullOrEmpty(btcKeyHex))
                return (null, "You must type in your encryption password first!");
            var btcSignature = Services.SignatureService.CreateSignature(btcKeyHex, btcSigMessage);
            
            if(btcSignature == "F" )
                return (null, $"Failed to produce signature for : {btcAddress}");

            var btcSignatureValid = Services.SignatureService.VerifySignature(btcSigMessage, btcSignature);

            if( btcSignatureValid == false )
                return (null, $"BTC Signature failed to validate for : {btcAddress}");

            txData = JsonConvert.SerializeObject(new 
            { 
                Function = "BTCAdnrCreate()", 
                Name = name, 
                BTCAddress = btcAddress,
                Signature = btcSignature,
                Message = btcSigMessage
            });

            adnrTx = new Transaction
            {
                Timestamp = timestamp,
                FromAddress = vfxAddress,
                ToAddress = "Adnr_Base",
                Amount = Globals.ADNRRequiredRBX,
                Fee = 0,
                Nonce = AccountStateTrei.GetNextNonce(vfxAddress),
                TransactionType = TransactionType.ADNR,
                Data = txData
            };

            adnrTx.Fee = FeeCalcService.CalculateTXFee(adnrTx);

            adnrTx.Build();

            var txHash = adnrTx.Hash;
            var sig = SignatureService.CreateSignature(txHash, privateKey, account.PublicKey);
            if (sig == "ERROR")
            {
                ErrorLogUtility.LogError($"Signing TX failed for ADNR Request on address {vfxAddress} for name {name}", "Adnr.CreateAdnrTx(string address, string name)");
                return (null, $"Signing TX failed for ADNR Request on address {vfxAddress} for name {name}");
            }

            adnrTx.Signature = sig;

            try
            {
                if (adnrTx.TransactionRating == null)
                {
                    var rating = await TransactionRatingService.GetTransactionRating(adnrTx);
                    adnrTx.TransactionRating = rating;
                }

                var result = await TransactionValidatorService.VerifyTX(adnrTx);
                if (result.Item1 == true)
                {
                    adnrTx.TransactionStatus = TransactionStatus.Pending;

                    if (account.IsValidating == true && (account.Balance - (adnrTx.Fee + adnrTx.Amount) < ValidatorService.ValidatorRequiredAmount()))
                    {
                        var validator = Validators.Validator.GetAll().FindOne(x => x.Address.ToLower() == adnrTx.FromAddress.ToLower());
                        using var send = NodeShutdown.BeginSend();
                        ValidatorService.StopValidating(validator);
                        await TransactionData.AddToPool(adnrTx);
                        await TransactionData.AddTxToWallet(adnrTx, true);
                        await AccountData.UpdateLocalBalance(adnrTx.FromAddress, (adnrTx.Fee + adnrTx.Amount));
                        await P2PClient.SendTXMempool(adnrTx);//send out to mempool
                    }
                    else if (account.IsValidating)
                    {
                        using var send = NodeShutdown.BeginSend();
                        await TransactionData.AddToPool(adnrTx);
                        await TransactionData.AddTxToWallet(adnrTx, true);
                        await AccountData.UpdateLocalBalance(adnrTx.FromAddress, (adnrTx.Fee + adnrTx.Amount));
                        await P2PValidatorClient.SendTXMempool(adnrTx);//send directly to adjs
                    }
                    else
                    {
                        using var send = NodeShutdown.BeginSend();
                        await TransactionData.AddToPool(adnrTx);
                        await TransactionData.AddTxToWallet(adnrTx, true);
                        await AccountData.UpdateLocalBalance(adnrTx.FromAddress, (adnrTx.Fee + adnrTx.Amount));
                        await P2PClient.SendTXMempool(adnrTx);//send out to mempool
                    }

                    return (adnrTx, "Success");
                }
                else
                {
                    ErrorLogUtility.LogError($"Transaction Failed Verify and was not Sent to Mempool. Error: {result.Item2}", "Adnr.CreateAdnrTx(string address, string name)");
                    return (null, $"Transaction Failed Verify and was not Sent to Mempool. Error: {result.Item2}");
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("Error: {0}", ex.ToString());
            }

            return (null, "Error. Please see message above.");
        }

        #endregion

        #region SignTransferAcceptance(string btcAddress, string name, string newOwner)
        /// <summary>
        /// The receiving side of a BTC name transfer: this wallet's key for <paramref name="btcAddress"/> signs that it
        /// accepts <paramref name="name"/> for <paramref name="newOwner"/>. The sender puts the result in the transfer.
        /// </summary>
        public static (string? Message, string? Signature, string? Error) SignTransferAcceptance(string btcAddress, string name, string newOwner)
        {
            var btcAccount = BitcoinAccount.GetBitcoinAccount(btcAddress);
            if (btcAccount == null)
                return (null, null, $"The receiving BTC address must sign the transfer, and its key is not in this wallet: {btcAddress}");
            var btcKeyHex = Services.BitcoinKeystore.GetPrivateKeyHex(btcAccount);
            if (string.IsNullOrEmpty(btcKeyHex))
                return (null, null, "You must type in your encryption password first!");

            var message = Services.BtcNameSignatures.Message(TimeUtil.GetTime(), newOwner, name);
            var signature = Services.SignatureService.CreateSignature(btcKeyHex, message);
            if (signature == "F")
                return (null, null, $"Failed to produce signature for : {btcAddress}");

            return (message, signature, null);
        }
        #endregion

        #region TransferAdnrTx(string fromAddress, string toAddress)
        public static async Task<(Transaction?, string)> TransferAdnrTx(string fromAddress, string toAddress, string toBtcAddress, string btcFromAddress,
            string? btcToMessage = null, string? btcToSignature = null)
        {
            Transaction? adnrTx = null;

            var account = AccountData.GetSingleAccount(fromAddress);
            if (account == null)
            {
                ErrorLogUtility.LogError($"Address is not found for : {fromAddress}", "BitcoinAdnr.CreateAdnrTx(string address, string name)");
                return (null, $"Address is not found for : {fromAddress}");
            }

            var txData = "";
            var timestamp = TimeUtil.GetTime();

            BigInteger b1 = BigInteger.Parse(account.GetKey, NumberStyles.AllowHexSpecifier);//converts hex private key into big int.
            PrivateKey privateKey = new PrivateKey("secp256k1", b1);

            if (Globals.LastBlock.Height + 1 >= Globals.BtcNameSignerOwnsAddressHeight)
            {
                if (btcToMessage == null || btcToSignature == null)
                {
                    var name = GetBitcoinAdnr()?.FindOne(x => x.BTCAddress == btcFromAddress && x.RBXAddress == fromAddress)?.Name;
                    if (name == null)
                        return (null, $"No BTC name found for : {btcFromAddress}");
                    var accepted = SignTransferAcceptance(toBtcAddress, name, toAddress);
                    if (accepted.Error != null)
                        return (null, accepted.Error);
                    btcToMessage = accepted.Message;
                    btcToSignature = accepted.Signature;
                }

                txData = JsonConvert.SerializeObject(new { Function = "BTCAdnrTransfer()", BTCToAddress = toBtcAddress, BTCFromAddress = btcFromAddress,
                    BTCToMessage = btcToMessage, BTCToSignature = btcToSignature });
            }
            else
            {
                txData = JsonConvert.SerializeObject(new { Function = "BTCAdnrTransfer()", BTCToAddress = toBtcAddress, BTCFromAddress = btcFromAddress });
            }

            adnrTx = new Transaction
            {
                Timestamp = timestamp,
                FromAddress = fromAddress,
                ToAddress = toAddress,
                Amount = Globals.ADNRRequiredRBX,
                Fee = 0,
                Nonce = AccountStateTrei.GetNextNonce(fromAddress),
                TransactionType = TransactionType.ADNR,
                Data = txData
            };

            adnrTx.Fee = FeeCalcService.CalculateTXFee(adnrTx);

            adnrTx.Build();

            var txHash = adnrTx.Hash;
            var sig = SignatureService.CreateSignature(txHash, privateKey, account.PublicKey);
            if (sig == "ERROR")
            {
                ErrorLogUtility.LogError($"Signing TX failed for ADNR Request on address {fromAddress}", "BitcoinAdnr.TransferAdnrTx(string fromAddress, string toAddress)");
                return (null, $"Signing TX failed for ADNR Request on address {fromAddress}");
            }

            adnrTx.Signature = sig;

            try
            {
                if (adnrTx.TransactionRating == null)
                {
                    var rating = await TransactionRatingService.GetTransactionRating(adnrTx);
                    adnrTx.TransactionRating = rating;
                }

                var result = await TransactionValidatorService.VerifyTX(adnrTx);
                if (result.Item1 == true)
                {
                    adnrTx.TransactionStatus = TransactionStatus.Pending;

                    if (account.IsValidating == true && (account.Balance - (adnrTx.Fee + adnrTx.Amount) < ValidatorService.ValidatorRequiredAmount()))
                    {
                        var validator = Validators.Validator.GetAll().FindOne(x => x.Address.ToLower() == adnrTx.FromAddress.ToLower());
                        using var send = NodeShutdown.BeginSend();
                        ValidatorService.StopValidating(validator);
                        await TransactionData.AddToPool(adnrTx);
                        await TransactionData.AddTxToWallet(adnrTx, true);
                        await AccountData.UpdateLocalBalance(adnrTx.FromAddress, (adnrTx.Fee + adnrTx.Amount));
                        await P2PClient.SendTXMempool(adnrTx);//send out to mempool

                    }
                    else if (account.IsValidating)
                    {
                        using var send = NodeShutdown.BeginSend();
                        await TransactionData.AddToPool(adnrTx);
                        await TransactionData.AddTxToWallet(adnrTx, true);
                        await AccountData.UpdateLocalBalance(adnrTx.FromAddress, (adnrTx.Fee + adnrTx.Amount));
                        await P2PValidatorClient.SendTXMempool(adnrTx);//send directly to adjs
                    }
                    else
                    {
                        using var send = NodeShutdown.BeginSend();
                        await TransactionData.AddToPool(adnrTx);
                        await TransactionData.AddTxToWallet(adnrTx, true);
                        await AccountData.UpdateLocalBalance(adnrTx.FromAddress, (adnrTx.Fee + adnrTx.Amount));
                        await P2PClient.SendTXMempool(adnrTx);//send out to mempool
                    }
                    return (adnrTx, "Success");
                }
                else
                {
                    ErrorLogUtility.LogError($"Transaction Failed Verify and was not Sent to Mempool. Error: {result.Item2}", "BitcoinAdnr.TransferAdnrTx(string fromAddress, string toAddress)");
                    return (null, $"Transaction Failed Verify and was not Sent to Mempool. Error: {result.Item2}");
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("Error: {0}", ex.ToString());
                ErrorLogUtility.LogError($"Unhandled Error: Message: {ex.ToString()}", "BitcoinAdnr.TransferAdnrTx(string fromAddress, string toAddress)");
            }

            return (null, "Error. Please see message above.");
        }
        #endregion

        #region DeleteAdnrTx(string address)
        public static async Task<(Transaction?, string)> DeleteAdnrTx(string address, string btcFromAddress)
        {
            Transaction? adnrTx = null;

            var account = AccountData.GetSingleAccount(address);
            if (account == null)
            {
                ErrorLogUtility.LogError($"Address is not found for : {address}", "BitcoinAdnr.CreateAdnrTx(string address, string name)");
                return (null, $"Address is not found for : {address}");
            }

            var txData = "";
            var timestamp = TimeUtil.GetTime();

            BigInteger b1 = BigInteger.Parse(account.GetKey, NumberStyles.AllowHexSpecifier);//converts hex private key into big int.
            PrivateKey privateKey = new PrivateKey("secp256k1", b1);

            txData = JsonConvert.SerializeObject(new { Function = "BTCAdnrDelete()", BTCFromAddress = btcFromAddress });

            adnrTx = new Transaction
            {
                Timestamp = timestamp,
                FromAddress = address,
                ToAddress = "Adnr_Base",
                Amount = Globals.ADNRRequiredRBX,
                Fee = 0,
                Nonce = AccountStateTrei.GetNextNonce(address),
                TransactionType = TransactionType.ADNR,
                Data = txData
            };

            adnrTx.Fee = FeeCalcService.CalculateTXFee(adnrTx);

            adnrTx.Build();

            var txHash = adnrTx.Hash;
            var sig = SignatureService.CreateSignature(txHash, privateKey, account.PublicKey);
            if (sig == "ERROR")
            {
                ErrorLogUtility.LogError($"Signing TX failed for ADNR Delete Request on address {address}", "BitcoinAdnr.DeleteAdnrTx(string address)");
                return (null, $"Signing TX failed for ADNR Delete Request on address {address}");
            }

            adnrTx.Signature = sig;

            try
            {
                if (adnrTx.TransactionRating == null)
                {
                    var rating = await TransactionRatingService.GetTransactionRating(adnrTx);
                    adnrTx.TransactionRating = rating;
                }

                var result = await TransactionValidatorService.VerifyTX(adnrTx);
                if (result.Item1 == true)
                {
                    adnrTx.TransactionStatus = TransactionStatus.Pending;

                    if (account.IsValidating == true && (account.Balance - (adnrTx.Fee + adnrTx.Amount) < ValidatorService.ValidatorRequiredAmount()))
                    {
                        var validator = Validators.Validator.GetAll().FindOne(x => x.Address.ToLower() == adnrTx.FromAddress.ToLower());
                        using var send = NodeShutdown.BeginSend();
                        ValidatorService.StopValidating(validator);
                        await TransactionData.AddToPool(adnrTx);
                        await TransactionData.AddTxToWallet(adnrTx, true);
                        await AccountData.UpdateLocalBalance(adnrTx.FromAddress, (adnrTx.Fee + adnrTx.Amount));
                        await P2PClient.SendTXMempool(adnrTx);//send out to mempool
                                                              //await P2PValidatorClient.SendTXMempool(txRequest);
                                                              //add method to send to nearest validators too
                                                              //}
                    }
                    else if (account.IsValidating)
                    {
                        using var send = NodeShutdown.BeginSend();
                        await TransactionData.AddToPool(adnrTx);
                        await TransactionData.AddTxToWallet(adnrTx, true);
                        await AccountData.UpdateLocalBalance(adnrTx.FromAddress, (adnrTx.Fee + adnrTx.Amount));
                        await P2PValidatorClient.SendTXMempool(adnrTx);//send directly to adjs
                    }
                    else
                    {
                        using var send = NodeShutdown.BeginSend();
                        await TransactionData.AddToPool(adnrTx);
                        await TransactionData.AddTxToWallet(adnrTx, true);
                        await AccountData.UpdateLocalBalance(adnrTx.FromAddress, (adnrTx.Fee + adnrTx.Amount));
                        await P2PClient.SendTXMempool(adnrTx);//send out to mempool
                    }
                    return (adnrTx, "Success");
                }
                else
                {
                    ErrorLogUtility.LogError($"Transaction Failed Verify and was not Sent to Mempool. Error: {result.Item2}", "BitcoinAdnr.DeleteAdnrTx(string address)");
                    return (null, $"Transaction Failed Verify and was not Sent to Mempool. Error: {result.Item2}");
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("Error: {0}", ex.ToString());
            }

            return (null, "Error. Please see message above.");
        }

        #endregion
    }
}
