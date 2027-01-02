using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Data;
using VerifiedXCore.EllipticCurve;
using VerifiedXCore.Models;
using VerifiedXCore.Models.DST;
using VerifiedXCore.Models.SmartContracts;
using VerifiedXCore.P2P;
using VerifiedXCore.Utilities;
using System;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Numerics;
using System.Security.Principal;
using System.Text;
using System.Xml.Linq;

namespace VerifiedXCore.Services
{
    public static class SmartContractService
    {
        #region MintSmartContractTx
        /// <param name="onNotSent">Told why, in TransactionData.NotSentMessage's words, when the transaction was not sent:
        /// this node's mempool did not take it, so it was not relayed (TransactionData.RelayOwn); null is then returned. One
        /// the mempool took is returned whatever the peers answered.</param>
        public static async Task<Transaction?> MintSmartContractTx(SmartContractMain scMain, TransactionType txType = TransactionType.NFT_MINT, Action<string>? onNotSent = null)
        {
            Transaction? scTx = null;

            var account = AccountData.GetSingleAccount(scMain.MinterAddress);
            if (account == null)
            {
                SCLogUtility.Log($"Minter address is not found for : {scMain.SmartContractUID}", "SmartContractService.MintSmartContractTx(SmartContractMain scMain)");
                return null;//Minter address is not found
            }

            var scStateTrei = SmartContractStateTrei.GetSmartContractState(scMain.SmartContractUID);

            if(scStateTrei != null)
            {
                SCLogUtility.Log($"This SC has already be minted : {scMain.SmartContractUID}", "SmartContractService.MintSmartContractTx(SmartContractMain scMain)");
                return null;// record already exist
            }

            var scData = await SmartContractReaderService.ReadSmartContract(scMain);

            var txData = "";

            var md5List = scMain.SmartContractAsset?.Location == "default"
                ? "NA"
                : await MD5Utility.GetMD5FromSmartContract(scMain);

            if (!string.IsNullOrWhiteSpace(scData.Item1))
            {
                var bytes = Encoding.Unicode.GetBytes(scData.Item1);
                var scBase64 = bytes.ToCompress().ToBase64();
                string function = scData.Item3 ? "TokenDeploy()" : "Mint()";
                var newSCInfo = new[]
                {
                    new { Function = function, ContractUID = scMain.SmartContractUID, Data = scBase64, MD5List = md5List}
                };

                txData = JsonConvert.SerializeObject(newSCInfo);
            }
            else
            {
                return null;
            }

            scTx = new Transaction
            {
                Timestamp = TimeUtil.GetTime(),
                FromAddress = scMain.MinterAddress,
                ToAddress = scMain.MinterAddress,
                Amount = 0.0M,
                Fee = 0,
                Nonce = AccountStateTrei.GetNextNonce(scMain.MinterAddress),
                TransactionType = scData.Item3 ? TransactionType.TKNZ_MINT : txType,
                Data = txData
            };

            scTx.Fee = FeeCalcService.CalculateTXFee(scTx);

            scTx.Build();

            var senderBalance = AccountStateTrei.GetAccountBalance(account.Address);
            if ((scTx.Amount + scTx.Fee) > senderBalance)
            {
                SCLogUtility.Log($"Balance insufficient to send SC : {scMain.SmartContractUID}", "SmartContractService.MintSmartContractTx(SmartContractMain scMain)");
                return null;//balance insufficient
            }

            BigInteger b1 = BigInteger.Parse(account.GetKey, NumberStyles.AllowHexSpecifier);//converts hex private key into big int.
            PrivateKey privateKey = new PrivateKey("secp256k1", b1);

            var txHash = scTx.Hash;
            var signature = SignatureService.CreateSignature(txHash, privateKey, account.PublicKey);
            if (signature == "ERROR")
            {
                SCLogUtility.Log($"Signing SC TX failed : {scMain.SmartContractUID}", "SmartContractService.MintSmartContractTx(SmartContractMain scMain)");
                return null; //TX sig failed
            }

            scTx.Signature = signature; //sigScript  = signature + '.' (this is a split char) + pubKey in Base58 format

            try
            {
                if (scTx.TransactionRating == null)
                {
                    var rating = await TransactionRatingService.GetTransactionRating(scTx);
                    scTx.TransactionRating = rating;
                }

                var result = await TransactionValidatorService.VerifyTX(scTx);
                if (result.Item1 == true)
                {
                    scTx.TransactionStatus = TransactionStatus.Pending;

                    if (await WalletService.SendTransaction(scTx, account) is { } notSent)
                    {
                        SCLogUtility.Log(TransactionData.NotSentMessage(scTx, notSent), "SmartContractService.MintSmartContractTx()");
                        onNotSent?.Invoke(TransactionData.NotSentMessage(scTx, notSent));
                        return null;
                    }
                    return scTx;
                }
                else
                {
                    SCLogUtility.Log($"Transaction Failed Verify and was not Sent to Mempool : {scMain.SmartContractUID}. Result: {result.Item2}", "SmartContractService.MintSmartContractTx(SmartContractMain scMain)");
                    var output = "Fail! Transaction Verify has failed.";
                    return null;
                }
            }
            catch (Exception ex)
            {                
                Console.WriteLine("Error: {0}", ex.ToString());
                SCLogUtility.Log($"Error Minting Smart Contract: {ex.ToString()}", "SmartContractService.MintSmartContractTx(SmartContractMain scMain)");
            }

            return null;
        }

        #endregion

        #region Update SC for BTC Tokenize

        /// <param name="onNotSent">Told why, in TransactionData.NotSentMessage's words, when the transaction was not sent:
        /// this node's mempool did not take it, so it was not relayed (TransactionData.RelayOwn); null is then returned. One
        /// the mempool took is returned whatever the peers answered.</param>
        public static async Task<Transaction?> UpdateSmartContractTX(SmartContractMain scMain, Action<string>? onNotSent = null)
        {
            Transaction? scTx = null;

            var account = AccountData.GetSingleAccount(scMain.MinterAddress);
            if (account == null)
            {
                SCLogUtility.Log($"Minter address is not found for : {scMain.SmartContractUID}", "SmartContractService.MintSmartContractTx(SmartContractMain scMain)");
                return null;//Minter address is not found
            }

            var scStateTrei = SmartContractStateTrei.GetSmartContractState(scMain.SmartContractUID);

            if (scStateTrei != null)
            {
                SCLogUtility.Log($"This SC has already be minted : {scMain.SmartContractUID}", "SmartContractService.MintSmartContractTx(SmartContractMain scMain)");
                return null;// record already exist
            }

            var scData = await SmartContractReaderService.ReadSmartContract(scMain);

            var txData = "";

            if (!string.IsNullOrWhiteSpace(scData.Item1))
            {
                var bytes = Encoding.Unicode.GetBytes(scData.Item1);
                var scBase64 = bytes.ToCompress().ToBase64();
                string function = "Update()";
                var newSCInfo = new[]
                {
                    new { Function = function, ContractUID = scMain.SmartContractUID, Data = scBase64 }
                };

                txData = JsonConvert.SerializeObject(newSCInfo);
            }
            else
            {
                return null;
            }

            scTx = new Transaction
            {
                Timestamp = TimeUtil.GetTime(),
                FromAddress = scMain.MinterAddress,
                ToAddress = scMain.MinterAddress,
                Amount = 0.0M,
                Fee = 0,
                Nonce = AccountStateTrei.GetNextNonce(scMain.MinterAddress),
                TransactionType = TransactionType.NFT_MINT,
                Data = txData
            };

            scTx.Fee = FeeCalcService.CalculateTXFee(scTx);

            scTx.Build();

            var senderBalance = AccountStateTrei.GetAccountBalance(account.Address);
            if ((scTx.Amount + scTx.Fee) > senderBalance)
            {
                SCLogUtility.Log($"Balance insufficient to send SC : {scMain.SmartContractUID}", "SmartContractService.MintSmartContractTx(SmartContractMain scMain)");
                return null;//balance insufficient
            }

            BigInteger b1 = BigInteger.Parse(account.GetKey, NumberStyles.AllowHexSpecifier);//converts hex private key into big int.
            PrivateKey privateKey = new PrivateKey("secp256k1", b1);

            var txHash = scTx.Hash;
            var signature = SignatureService.CreateSignature(txHash, privateKey, account.PublicKey);
            if (signature == "ERROR")
            {
                SCLogUtility.Log($"Signing SC TX failed : {scMain.SmartContractUID}", "SmartContractService.MintSmartContractTx(SmartContractMain scMain)");
                return null; //TX sig failed
            }

            scTx.Signature = signature; //sigScript  = signature + '.' (this is a split char) + pubKey in Base58 format

            try
            {
                if (scTx.TransactionRating == null)
                {
                    var rating = await TransactionRatingService.GetTransactionRating(scTx);
                    scTx.TransactionRating = rating;
                }

                var result = await TransactionValidatorService.VerifyTX(scTx);
                if (result.Item1 == true)
                {
                    scTx.TransactionStatus = TransactionStatus.Pending;

                    if (await WalletService.SendTransaction(scTx, account) is { } notSent)
                    {
                        SCLogUtility.Log(TransactionData.NotSentMessage(scTx, notSent), "SmartContractService.UpdateSmartContractTX()");
                        onNotSent?.Invoke(TransactionData.NotSentMessage(scTx, notSent));
                        return null;
                    }
                    return scTx;
                }
                else
                {
                    SCLogUtility.Log($"Transaction Failed Verify and was not Sent to Mempool : {scMain.SmartContractUID}. Result: {result.Item2}", "SmartContractService.MintSmartContractTx(SmartContractMain scMain)");
                    var output = "Fail! Transaction Verify has failed.";
                    return null;
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("Error: {0}", ex.ToString());
                SCLogUtility.Log($"Error Minting Smart Contract: {ex.ToString()}", "SmartContractService.MintSmartContractTx(SmartContractMain scMain)");
            }

            return null;
        }

        #endregion

        #region TransferSmartContract
        /// <summary>How long a route waits for a contract's files to reach the beacon before it answers that they are still on their way.</summary>
        internal static TimeSpan UploadPatience = TimeSpan.FromSeconds(20);

        /// <summary>
        /// For a route that answers a transfer whose files go to a beacon first: runs <paramref name="send"/>, which is handed
        /// what to call once the files are up, and waits for what came of it, so the route answers what was sent and not what it
        /// hopes for. Null when the files are still on their way after <see cref="UploadPatience"/>, or when this node begins to
        /// exit: nothing is sent yet then, and it goes on without the route.
        /// </summary>
        internal static async Task<(Transaction? Tx, string? Why)?> SentOrUploading(Func<Action, Task<(Transaction? Tx, string? Why)>> send)
        {
            var uploaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var sending = send(() => uploaded.TrySetResult());
            await Task.WhenAny(sending, uploaded.Task, NodeShutdown.Begins, Task.Delay(UploadPatience));
            if (!sending.IsCompleted && !uploaded.Task.IsCompleted) return null;
            return await sending;
        }

        /// <summary>What a route says of a transfer whose files are still on their way to the beacon (<see cref="SentOrUploading"/>).</summary>
        internal const string StillUploadingWords = "The transfer has started but is not sent yet: its files are still being uploaded. Its transaction appears in this wallet once it is made: look there, and in this node's log, before starting it again.";
        /// <summary>Its RelayStatus (see NotRelayedAnswer).</summary>
        internal const string UploadingStatus = "Uploading";

        /// <summary>Makes a contract's transfer and sends it. The transaction, once it was sent; otherwise why it was not.</summary>
        /// <param name="uploaded">Called once its files are at the beacon, or none has to go there.</param>
        public static async Task<(Transaction? Tx, string? Why)> TransferSmartContract(SmartContractMain scMain, string toAddress, BeaconNodeInfo? beaconNodeInfo, string md5List = "NA", string backupURL = "", bool isReserveAccount = false, PrivateKey? reserveAccountKey = null, int unlockTime = 0, TransactionType txType = TransactionType.NFT_TX, Action? uploaded = null)
        {
            var scTx = new Transaction();
            try
            {
                var aqDB = AssetQueue.GetAssetQueue();
                if(aqDB == null)
                {
                    SCLogUtility.Log($"AssetQueue DB was null.", "SmartContractService.TransferSmartContract()");
                    return (null, "The transfer was not sent: this node's asset queue could not be read.");
                }

                var aq = aqDB.Query().Where(x => x.SmartContractUID == scMain.SmartContractUID && x.AssetTransferType == AssetQueue.TransferType.Upload && x.IsComplete != true).FirstOrDefault();
                var assets = await NFTAssetFileUtility.GetAssetListFromSmartContract(scMain);

                bool beaconSendFinalResult = true;
                if (assets.Count() > 0 && beaconNodeInfo != null)
                {
                    SCLogUtility.Log($"SC Asset Transfer Beginning for: {scMain.SmartContractUID}. Assets: {assets}", "SCV1Controller.TransferSmartContract()");
                    foreach (var asset in assets)
                    {
                        var sendResult = await BeaconUtility.SendAssets_New(scMain.SmartContractUID, asset, beaconNodeInfo.Beacons.BeaconLocator);
                        if (!sendResult)
                            beaconSendFinalResult = false;

                        await Task.Delay(1000);
                    }

                    beaconNodeInfo.Uploading = false;
                    Globals.Beacon[beaconNodeInfo.IPAddress] = beaconNodeInfo;

                    SCLogUtility.Log($"SC Asset Transfer Done for: {scMain.SmartContractUID}.", "SCV1Controller.TransferSmartContract()");
                }
                uploaded?.Invoke();
                if (beaconSendFinalResult)
                {
                    var scst = SmartContractStateTrei.GetSmartContractState(scMain.SmartContractUID);

                    if (scst == null)
                    {
                        if (aq != null)
                            aqDB.DeleteSafe(aq.Id);
                        SCLogUtility.Log($"Failed to find SC Locally. SCUID: {scMain.SmartContractUID}", "SmartContractService.TransferSmartContract()");
                        return (null, $"The transfer was not sent: smart contract {scMain.SmartContractUID} was not found on chain.");
                    }

                    toAddress = toAddress.Replace(" ", "");

                    var account = AccountData.GetSingleAccount(scst.OwnerAddress);
                    var rAccount = isReserveAccount ? ReserveAccount.GetReserveAccountSingle(scst.OwnerAddress) : null;
                    if (account == null && rAccount == null)
                    {
                        if (aq != null)
                            aqDB.DeleteSafe(aq.Id);
                        SCLogUtility.Log($"Minter address not found. SCUID: {scMain.SmartContractUID}", "SmartContractService.TransferSmartContract()");
                        return (null, $"The transfer was not sent: the contract's owner {scst.OwnerAddress} is not in this wallet.");
                    }
                    var fromAddress = !isReserveAccount ? account?.Address : rAccount?.Address;
                    var publicKey = !isReserveAccount ? account?.PublicKey : rAccount?.PublicKey;
                    var privateKey = !isReserveAccount ? account?.GetPrivKey : reserveAccountKey;

                    var txData = "";

                    // A copy whose texts are not whole carries the chain's own code, and so does a vault (its transfer must carry its
                    // stored code exactly, LedgerIntegrityRules.VaultCodeUnchanged); any other carries the code written from the copy.
                    var chainCode = scMain.TextsOnChain || VerifiedXCore.Bitcoin.Services.VBTCService.IsVbtcV2Contract(scst);
                    var scText = chainCode ? null : (await SmartContractReaderService.ReadSmartContract(scMain)).Item1;
                    if (chainCode || !string.IsNullOrWhiteSpace(scText))
                    {
                        var scBase64 = chainCode ? scst.ContractData : SmartContractUtility.Compress(Encoding.Unicode.GetBytes(scText!)).ToBase64();
                        var newSCInfo = new[]
                        {
                        new { Function = "Transfer()", ContractUID = scMain.SmartContractUID, ToAddress = toAddress, Data = scBase64,
                            Locators = beaconNodeInfo != null ? beaconNodeInfo.Beacons.BeaconLocator : "NA", MD5List = md5List, BackupURL = backupURL != "" ? backupURL : "NA"}
                    };

                        txData = JsonConvert.SerializeObject(newSCInfo);
                    }

                    scTx = new Transaction
                    {
                        Timestamp = TimeUtil.GetTime(),
                        FromAddress = fromAddress,
                        ToAddress = toAddress,
                        Amount = 0.0M,
                        Fee = 0,
                        Nonce = AccountStateTrei.GetNextNonce(fromAddress),
                        TransactionType = txType,
                        Data = txData,
                        UnlockTime = rAccount != null ? TimeUtil.GetReserveSendTime(unlockTime) : null
                    };

                    scTx.Fee = FeeCalcService.CalculateTXFee(scTx);

                    scTx.Build();

                    var senderBalance = AccountStateTrei.GetAccountBalance(fromAddress);
                    if ((scTx.Amount + scTx.Fee) > senderBalance)
                    {
                        if (aq != null)
                            aqDB.DeleteSafe(aq.Id);
                        scTx.TransactionStatus = TransactionStatus.Failed;
                        await TransactionData.AddTxToWallet(scTx, true);
                        SCLogUtility.Log($"Balance insufficient. SCUID: {scMain.SmartContractUID}", "SmartContractService.TransferSmartContract()");
                        return (null, $"The transfer was not sent: {fromAddress} has {senderBalance} VFX and the transfer takes {scTx.Amount + scTx.Fee} VFX.");
                    }

                    //BigInteger b1 = BigInteger.Parse(account.GetKey, NumberStyles.AllowHexSpecifier);//converts hex private key into big int.
                    //PrivateKey privateKey = isReserveAccount && reserveAccountKey != null ? reserveAccountKey : new PrivateKey("secp256k1", b1);

                    if (privateKey == null)
                    {
                        if (aq != null)
                            aqDB.DeleteSafe(aq.Id);
                        scTx.TransactionStatus = TransactionStatus.Failed;
                        await TransactionData.AddTxToWallet(scTx, true);
                        SCLogUtility.Log($"Private key was null for account {fromAddress}", "SmartContractService.TransferSmartContract()");
                        return (null, $"The transfer was not sent: this wallet has no private key for {fromAddress}.");
                    }

                    var txHash = scTx.Hash;
                    var signature = SignatureService.CreateSignature(txHash, privateKey, publicKey);
                    if (signature == "ERROR")
                    {
                        if (aq != null)
                            aqDB.DeleteSafe(aq.Id);
                        scTx.TransactionStatus = TransactionStatus.Failed;
                        await TransactionData.AddTxToWallet(scTx, true);
                        SCLogUtility.Log($"TX Signature Failed. SCUID: {scMain.SmartContractUID}", "SmartContractService.TransferSmartContract()");
                        return (null, "The transfer was not sent: it could not be signed.");
                    }

                    scTx.Signature = signature; //sigScript  = signature + '.' (this is a split char) + pubKey in Base58 format

                
                    if (scTx.TransactionRating == null)
                    {
                        var rating = await TransactionRatingService.GetTransactionRating(scTx);
                        scTx.TransactionRating = rating;
                    }

                    var result = await TransactionValidatorService.VerifyTX(scTx);
                    if (result.Item1 == true)
                    {
                        scTx.TransactionStatus = TransactionStatus.Pending;
                        string? notSent = null;

                        if (account != null)
                        {
                            notSent = await WalletService.SendTransaction(scTx, account);
                        }
                        if(rAccount != null)
                        {
                            notSent = await WalletService.SendReserveTransaction(scTx, rAccount, true);
                        }
                        
                        // Nothing was sent, so nothing completes the upload that is queued: left there it would refuse the next transfer.
                        if (notSent != null && aq != null)
                            aqDB.DeleteSafe(aq.Id);
                        SCLogUtility.Log(notSent == null ? $"TX Success. SCUID: {scMain.SmartContractUID}" : TransactionData.NotSentMessage(scTx, notSent), "SmartContractService.TransferSmartContract()");
                        return notSent == null ? (scTx, null) : (null, TransactionData.NotSentMessage(scTx, notSent));
                    }
                    else
                    {
                        if (aq != null)
                            aqDB.DeleteSafe(aq.Id);
                        scTx.TransactionStatus = TransactionStatus.Failed;
                        await TransactionData.AddTxToWallet(scTx, true);
                        SCLogUtility.Log($"Error Transfer Failed TX Verify: {scMain.SmartContractUID}. Result: {result.Item2}", "SmartContractService.TransferSmartContract()");
                        return (null, $"The transfer was not sent: {result.Item2}");
                    }
                
                }
                else
                {
                    if (aq != null)
                        aqDB.DeleteSafe(aq.Id);
                    SCLogUtility.Log($"Failed to upload to Beacon - TX terminated. Data: scUID: {scMain.SmartContractUID} | toAddres: {toAddress} | Locator: {beaconNodeInfo?.Beacons.BeaconLocator ?? "NA"} | MD5List: {md5List} | backupURL: {backupURL}", "SCV1Controller.TransferNFT()");
                    return (null, "The transfer was not sent: its files could not be uploaded to the beacon.");
                }
            }
            catch (Exception ex)
            {
                var aqDB = AssetQueue.GetAssetQueue();
                if (aqDB == null)
                {
                    SCLogUtility.Log($"AssetQueue DB was null.", "SmartContractService.TransferSmartContract()");
                    return (null, "The transfer was not sent: this node's asset queue could not be read.");
                }

                var aq = aqDB.Query().Where(x => x.SmartContractUID == scMain.SmartContractUID && x.AssetTransferType == AssetQueue.TransferType.Upload && x.IsComplete != true).FirstOrDefault();

                scTx.Timestamp = TimeUtil.GetTime();
                scTx.TransactionStatus = TransactionStatus.Failed;
                scTx.TransactionType = TransactionType.NFT_TX;
                scTx.ToAddress = toAddress;
                scTx.FromAddress = !string.IsNullOrEmpty(scTx.FromAddress) ? scTx.FromAddress : "FAIL";
                scTx.Amount = 0.0M;
                scTx.Fee = 0;
                scTx.Nonce = scTx.Nonce != 0 ? scTx.Nonce : 0;

                scTx.Fee = FeeCalcService.CalculateTXFee(scTx);
                scTx.Signature = "FAIL";

                scTx.Build();

                scTx.TransactionRating = TransactionRating.F;

                if(aq != null)
                    aqDB.DeleteSafe(aq.Id);
                await TransactionData.AddTxToWallet(scTx, true);
                SCLogUtility.Log($"Error Transferring Smart Contract: {ex.ToString()}", "SmartContractService.TransferSmartContract()");
                return (null, $"The transfer was not sent: {ApiErrorText.For(ex)}");
            }
        }

        #endregion

        #region Start Transfer Sale
        /// <summary>Makes the transaction that starts a sale and sends it. The transaction, once it was sent; otherwise why it was not.</summary>
        /// <param name="uploaded">Called once its files are at the beacon, or none has to go there.</param>
        public static async Task<(Transaction? Tx, string? Why)> StartTransferSaleSmartContractTX(SmartContractMain scMain, string scUID, string toAddress, decimal amountSoldFor, string purchaseKey, BeaconNodeInfo beaconNodeInfo, string md5List = "NA", string backupURL = "", Action? uploaded = null)
        {
            Transaction? scTx = null;

            var smartContractStateTrei = SmartContractStateTrei.GetSmartContractState(scUID);

            SCLogUtility.Log("1", "SmartContractService.StartSaleSmartContractTX");

            if (smartContractStateTrei == null) return NotStarted($"smart contract {scUID} was not found on chain");

            SCLogUtility.Log("2", "SmartContractService.StartSaleSmartContractTX");

            if (scMain == null) return NotStarted("the contract is not in this wallet");

            SCLogUtility.Log("3", "SmartContractService.StartSaleSmartContractTX");

            var account = AccountData.GetSingleAccount(smartContractStateTrei.OwnerAddress);
            if (account == null) return NotStarted($"the contract's owner {smartContractStateTrei.OwnerAddress} is not in this wallet");//Owner address not found.

            SCLogUtility.Log("4", "SmartContractService.StartSaleSmartContractTX");

            var keyToSign = purchaseKey;

            var txData = JsonConvert.SerializeObject(new { Function = "M_Sale_Start()", ContractUID = scUID, NextOwner = toAddress, SoldFor = amountSoldFor, KeySign = keyToSign, Locators = beaconNodeInfo.Beacons.BeaconLocator });

            scTx = new Transaction
            {
                Timestamp = TimeUtil.GetTime(),
                FromAddress = account.Address,
                ToAddress = toAddress,
                Amount = 0.0M,
                Fee = 0,
                Nonce = AccountStateTrei.GetNextNonce(account.Address),
                TransactionType = TransactionType.NFT_SALE,
                Data = txData
            };

            scTx.Fee = FeeCalcService.CalculateTXFee(scTx);

            scTx.Build();

            var senderBalance = AccountStateTrei.GetAccountBalance(account.Address);

            SCLogUtility.Log("5", "SmartContractService.StartSaleSmartContractTX");
            if ((scTx.Amount + scTx.Fee) > senderBalance) return NotStarted($"{account.Address} has {senderBalance} VFX and it takes {scTx.Amount + scTx.Fee} VFX");//balance insufficient
            SCLogUtility.Log("6", "SmartContractService.StartSaleSmartContractTX");
            var privateKey = account.GetPrivKey;

            if (privateKey == null) return NotStarted($"this wallet has no private key for {account.Address}");

            SCLogUtility.Log("7", "SmartContractService.StartSaleSmartContractTX");
            var txHash = scTx.Hash;
            var signature = SignatureService.CreateSignature(txHash, privateKey, account.PublicKey);
            if (signature == "ERROR") return NotStarted("it could not be signed"); //TX sig failed
            SCLogUtility.Log("8", "SmartContractService.StartSaleSmartContractTX");
            scTx.Signature = signature;

            try
            {
                if (scTx.TransactionRating == null)
                {
                    var rating = await TransactionRatingService.GetTransactionRating(scTx);
                    scTx.TransactionRating = rating;
                }

                var result = await TransactionValidatorService.VerifyTX(scTx);

                if (!result.Item1)
                    SCLogUtility.Log($"Failed TX Verify. Reason: {result.Item2}", "SmartContractService.StartSaleSmartContractTX");

                if (!result.Item1) return NotStarted(result.Item2);

                SCLogUtility.Log("9", "SmartContractService.StartSaleSmartContractTX");

                if (!Globals.Beacons.Any())
                {
                    SCLogUtility.Log("Error - You do not have any beacons stored.", "SmartContratService.StartSaleSmartContractTX()");
                    return NotStarted("you do not have any beacons stored");
                }
                else
                {

                    toAddress = toAddress.Replace(" ", "").ToAddressNormalize();
                    var localAddress = AccountData.GetSingleAccount(toAddress);

                    var assets = await NFTAssetFileUtility.GetAssetListFromSmartContract(scMain);

                    SCLogUtility.Log($"Sending the following assets for upload: {md5List}", "SmartContratService.StartSaleSmartContractTX()");

                    bool burResult = false;
                    if (localAddress == null)
                    {
                        burResult = await P2PClient.BeaconUploadRequest(beaconNodeInfo, assets, scMain.SmartContractUID, toAddress, md5List).WaitAsync(new TimeSpan(0, 0, 10));
                        SCLogUtility.Log($"NFT Beacon Upload Request Completed. SCUID: {scMain.SmartContractUID}", "SmartContratService.StartSaleSmartContractTX()");
                    }
                    else
                    {
                        burResult = true;
                    }

                    if (burResult == true)
                    {
                        var aqResult = AssetQueue.CreateAssetQueueItem(scMain.SmartContractUID, toAddress, beaconNodeInfo.Beacons.BeaconLocator, md5List, assets,
                            AssetQueue.TransferType.Upload);
                        SCLogUtility.Log($"NFT Asset Queue Items Completed. SCUID: {scMain.SmartContractUID}", "SmartContratService.StartSaleSmartContractTX()");

                        if (aqResult)
                        {
                            //_ = Task.Run(() => SendBeaconAssetsFromSale(scMain, toAddress, connectedBeacon, md5List));
                            bool beaconSendFinalResult = true;
                            if (assets.Count() > 0)
                            {
                                SCLogUtility.Log($"NFT Asset Transfer Beginning for: {scMain.SmartContractUID}. Assets: {assets}", "SCV1Controller.TransferNFT()");
                                foreach (var asset in assets)
                                {
                                    var sendResult = await BeaconUtility.SendAssets_New(scMain.SmartContractUID, asset, beaconNodeInfo.Beacons.BeaconLocator);
                                    if (!sendResult)
                                        beaconSendFinalResult = false;
                                }

                                beaconNodeInfo.Uploading = false;
                                Globals.Beacon[beaconNodeInfo.IPAddress] = beaconNodeInfo;

                                SCLogUtility.Log($"NFT Asset Transfer Done for: {scMain.SmartContractUID}.", "SCV1Controller.TransferNFT()");
                            }

                            uploaded?.Invoke();
                            if (beaconSendFinalResult)
                            {
                                scTx.TransactionStatus = TransactionStatus.Pending;

                                if (await WalletService.SendTransaction(scTx, account) is { } notSent)
                                {
                                    DropQueuedUpload(scMain.SmartContractUID);
                                    return (null, TransactionData.NotSentMessage(scTx, notSent));
                                }

                                return (scTx, null);
                            }
                            else
                            {
                                SCLogUtility.Log($"Failed to upload to Beacon - TX terminated. Data: scUID: {scMain.SmartContractUID} | toAddres: {toAddress} | Locator: {beaconNodeInfo.Beacons.BeaconLocator} | MD5List: {md5List}", "SmartContractService.StartSaleSmartContractTX()");
                                DropQueuedUpload(scMain.SmartContractUID);
                                return NotStarted("its files could not be uploaded to the beacon");
                            }
                        }
                        else
                        {
                            SCLogUtility.Log($"Failed to add upload to Asset Queue - TX terminated. Data: scUID: {scMain.SmartContractUID} | toAddres: {toAddress} | Locator: {beaconNodeInfo.Beacons.BeaconLocator} | MD5List: {md5List}", "SmartContratService.StartSaleSmartContractTX()");
                            return NotStarted("its upload could not be queued (another transfer of this contract may still be uploading)");
                        }
                    }
                    else
                    {
                        SCLogUtility.Log($"Beacon upload failed. Result was : {burResult}", "SmartContratService.StartSaleSmartContractTX()");
                        return NotStarted("the beacon did not take the request to upload its files");
                    }
                }
            }
            catch (Exception ex)
            {
                SCLogUtility.Log($"The sale of {scUID} was not started: {ex}", "SmartContractService.StartSaleSmartContractTX");
                return NotStarted(ApiErrorText.For(ex));
            }

            static (Transaction?, string?) NotStarted(string why) => (null, $"The sale was not started: {why.TrimEnd('.')}.");
        }

        /// <summary>Takes a contract's queued upload out: nothing was sent, so nothing completes it, and left there it would refuse the next transfer.</summary>
        private static void DropQueuedUpload(string scUID) =>
            AssetQueue.GetAssetQueue()?.DeleteManySafe(x => x.SmartContractUID == scUID && x.AssetTransferType == AssetQueue.TransferType.Upload && x.IsComplete != true);
        #endregion

        #region Complete Transfer Sale
        public static async Task<(Transaction?, string)> CompleteTransferSaleSmartContractTX(string scUID, string toAddress, decimal amountSoldFor, string keySign)
        {
            Transaction? scTx = null;
            bool isRoyalty = false;
            decimal royaltyAmount = 0.0M;
            string royaltyPayTo = "";
            List<Transaction> scTxList = new List<Transaction>();

            var smartContractStateTrei = SmartContractStateTrei.GetSmartContractState(scUID);
            if (smartContractStateTrei == null)
                return (null, $"Could not find State record for smart contract: {scUID}");

            if (smartContractStateTrei.NextOwner == null)
                return (null, "There was no next owner identified on the state trei level.");

            var account = AccountData.GetSingleAccount(smartContractStateTrei.NextOwner);
            if (account == null)
                return (null, $"Next owner is {smartContractStateTrei.NextOwner}, but this account was not found within your wallet.");//Owner address not found.

            var senderBalance = AccountStateTrei.GetAccountBalance(account.Address);

            var privateKey = account.GetPrivKey;

            try
            {
                var scMain = SmartContractMain.ReadStored(smartContractStateTrei);
                if (scMain.Features != null)
                {
                    var royalty = scMain.Features?.Where(x => x.FeatureName == FeatureName.Royalty).FirstOrDefault();
                    if (royalty != null)
                    {
                        //calc royalty
                        var royaltyDetails = (RoyaltyFeature)royalty.FeatureFeatures;
                        isRoyalty = true;
                        royaltyAmount = royaltyDetails.RoyaltyAmount;
                        royaltyPayTo = royaltyDetails.RoyaltyPayToAddress;

                        var royaltyRBX = amountSoldFor * royaltyAmount;
                        var saleRBXLessRoyalty = amountSoldFor - royaltyRBX;

                        var payRoyaltyOff = amountSoldFor - (saleRBXLessRoyalty + royaltyRBX) > 1.0M ? false : true;
                        if (!payRoyaltyOff)
                            return (null, $"The Royalty VS amount being paid is not settling. Please verify all things are correct. Royalty % {royaltyAmount}.  Amount Sold For: {amountSoldFor}. Royalty Due: {royaltyRBX}. Sale less the royalty {saleRBXLessRoyalty}");

                        Transaction scSaleTx = new Transaction
                        {
                            Timestamp = TimeUtil.GetTime(),
                            FromAddress = account.Address,
                            ToAddress = toAddress,
                            Amount = LedgerIntegrityRules.SpellForNextBlock(saleRBXLessRoyalty, legacy: saleRBXLessRoyalty),
                            Fee = 0,
                            Nonce = AccountStateTrei.GetNextNonce(account.Address),
                            TransactionType = TransactionType.NFT_SALE,
                            Data = JsonConvert.SerializeObject(new { Function = "M_Sale_Complete()", ContractUID = scUID, Royalty = true, RoyaltyAmount = royaltyRBX, RoyaltyPaidTo = royaltyPayTo, TXNum = "1/2" })
                        };

                        scSaleTx.Fee = FeeCalcService.CalculateTXFee(scSaleTx);

                        scSaleTx.Build();

                        if ((scSaleTx.Amount + scSaleTx.Fee) > senderBalance)
                            return (null, "Amount exceeds balance.");//balance insufficient

                        if (privateKey == null)
                            return (null, "Private key was null.");

                        var txHashRoyaltyPay = scSaleTx.Hash;
                        var signatureRoyaltyPay = SignatureService.CreateSignature(txHashRoyaltyPay, privateKey, account.PublicKey);
                        if (signatureRoyaltyPay == "ERROR")
                            return (null, "Failed to create signature."); //TX sig failed

                        scSaleTx.Signature = signatureRoyaltyPay;

                        if (scSaleTx.TransactionRating == null)
                        {
                            var rating = await TransactionRatingService.GetTransactionRating(scSaleTx);
                            scSaleTx.TransactionRating = rating;
                        }

                        scTxList.Add(scSaleTx);

                        Transaction scRoyaltyTx = new Transaction
                        {
                            Timestamp = TimeUtil.GetTime(),
                            FromAddress = account.Address,
                            ToAddress = royaltyPayTo,
                            Amount = LedgerIntegrityRules.SpellForNextBlock(royaltyRBX, legacy: royaltyRBX),
                            Fee = 0,
                            Nonce = AccountStateTrei.GetNextNonce(account.Address),
                            TransactionType = TransactionType.NFT_SALE,
                            Data = JsonConvert.SerializeObject(new { Function = "M_Sale_Complete()", ContractUID = scUID, Royalty = true, TXNum = "2/2" })
                        };

                        scRoyaltyTx.Fee = FeeCalcService.CalculateTXFee(scRoyaltyTx);

                        scRoyaltyTx.Build();

                        if ((scRoyaltyTx.Amount + scRoyaltyTx.Fee) > senderBalance)
                            return (null, "Amount exceeds balance.");//balance insufficient

                        if (privateKey == null)
                            return (null, "Private key was null.");

                        var txHashRoyalty = scRoyaltyTx.Hash;
                        var signatureRoyalty = SignatureService.CreateSignature(txHashRoyalty, privateKey, account.PublicKey);
                        if (signatureRoyalty == "ERROR")
                            return (null, "Failed to create signature."); //TX sig failed

                        scRoyaltyTx.Signature = signatureRoyalty;

                        if (scRoyaltyTx.TransactionRating == null)
                        {
                            var rating = await TransactionRatingService.GetTransactionRating(scRoyaltyTx);
                            scRoyaltyTx.TransactionRating = rating;
                        }

                        scTxList.Add(scRoyaltyTx);
                    }
                    else
                    {
                        Transaction scSaleTx = new Transaction
                        {
                            Timestamp = TimeUtil.GetTime(),
                            FromAddress = account.Address,
                            ToAddress = toAddress,
                            Amount = LedgerIntegrityRules.SpellForNextBlock(amountSoldFor, legacy: amountSoldFor),
                            Fee = 0,
                            Nonce = AccountStateTrei.GetNextNonce(account.Address),
                            TransactionType = TransactionType.NFT_SALE,
                            Data = JsonConvert.SerializeObject(new { Function = "M_Sale_Complete()", ContractUID = scUID })
                        };

                        scSaleTx.Fee = FeeCalcService.CalculateTXFee(scSaleTx);

                        scSaleTx.Build();

                        if ((scSaleTx.Amount + scSaleTx.Fee) > senderBalance)
                            return (null, "Amount exceeds balance.");//balance insufficient

                        if (privateKey == null)
                            return (null, "Private key was null.");

                        var txHashNoRoyalty = scSaleTx.Hash;
                        var signatureNoRoyalty = SignatureService.CreateSignature(txHashNoRoyalty, privateKey, account.PublicKey);
                        if (signatureNoRoyalty == "ERROR")
                            return (null, "Failed to create signature."); //TX sig failed

                        scSaleTx.Signature = signatureNoRoyalty;

                        if (scSaleTx.TransactionRating == null)
                        {
                            var rating = await TransactionRatingService.GetTransactionRating(scSaleTx);
                            scSaleTx.TransactionRating = rating;
                        }

                        scTxList.Add(scSaleTx);
                    }
                }
                else
                {
                    Transaction scSaleTx = new Transaction
                    {
                        Timestamp = TimeUtil.GetTime(),
                        FromAddress = account.Address,
                        ToAddress = toAddress,
                        Amount = LedgerIntegrityRules.SpellForNextBlock(amountSoldFor, legacy: amountSoldFor),
                        Fee = 0,
                        Nonce = AccountStateTrei.GetNextNonce(account.Address),
                        TransactionType = TransactionType.NFT_SALE,
                        Data = JsonConvert.SerializeObject(new { Function = "M_Sale_Complete()", ContractUID = scUID })
                    };

                    scSaleTx.Fee = FeeCalcService.CalculateTXFee(scSaleTx);

                    scSaleTx.Build();

                    if ((scSaleTx.Amount + scSaleTx.Fee) > senderBalance)
                        return (null, "Amount exceeds balance.");//balance insufficient

                    if (privateKey == null)
                        return (null, "Private key was null.");

                    var txHashNoRoyalty = scSaleTx.Hash;
                    var signatureNoRoyalty = SignatureService.CreateSignature(txHashNoRoyalty, privateKey, account.PublicKey);
                    if (signatureNoRoyalty == "ERROR")
                        return (null, "Failed to create signature."); //TX sig failed

                    scSaleTx.Signature = signatureNoRoyalty;

                    if (scSaleTx.TransactionRating == null)
                    {
                        var rating = await TransactionRatingService.GetTransactionRating(scSaleTx);
                        scSaleTx.TransactionRating = rating;
                    }

                    scTxList.Add(scSaleTx);
                }
            }
            catch (Exception ex)
            {
                return (null, $"Unknown error decompiling SC. Error: {ApiErrorText.For(ex)}");
            }

            var txData = JsonConvert.SerializeObject(new { Function = "M_Sale_Complete()", ContractUID = scUID, Royalty = isRoyalty, RoyaltyAmount = royaltyAmount, RoyaltyPayTo = royaltyPayTo, Transactions = scTxList, KeySign = keySign });

            scTx = new Transaction
            {
                Timestamp = TimeUtil.GetTime(),
                FromAddress = account.Address,
                ToAddress = toAddress,
                Amount = 0.0M,
                Fee = 0,
                Nonce = AccountStateTrei.GetNextNonce(account.Address),
                TransactionType = TransactionType.NFT_SALE,
                Data = txData
            };

            scTx.Fee = FeeCalcService.CalculateTXFee(scTx);

            scTx.Build();

            if ((scTx.Amount + scTx.Fee + scTxList.Select(x => x.Amount + x.Fee).Sum()) > senderBalance)  // not sure about this... double check.
                return (null, "Amount exceeds balance.");//balance insufficient

            if (privateKey == null)
                return (null, "Private key was null.");

            var txHash = scTx.Hash;
            var signature = SignatureService.CreateSignature(txHash, privateKey, account.PublicKey);
            if (signature == "ERROR")
                return (null, "Failed to create signature."); //TX sig failed

            scTx.Signature = signature;

            // The bid this completion pays is used (as in CompleteSaleSmartContractTX): a re-minted UID cannot have it paid again.
            Bid.MarkAutoCompleted(account.Address, keySign, scUID);

            try
            {
                if (scTx.TransactionRating == null)
                {
                    var rating = await TransactionRatingService.GetTransactionRating(scTx);
                    scTx.TransactionRating = rating;
                }

                var result = await TransactionValidatorService.VerifyTX(scTx);

                if (!result.Item1)
                    return (null, $"Transaction failed to verify. Reason: {result.Item2}");

                scTx.TransactionStatus = TransactionStatus.Pending;

                var specialAmount = scTx.Amount + scTx.Fee + scTxList.Select(x => x.Amount + x.Fee).Sum();

                if (await WalletService.SendTransaction(scTx, account, specialAmount) is { } notSent)
                    return (null, TransactionData.NotSentMessage(scTx, notSent));

                return (scTx, "TX Sent to Mempool");
            }
            catch { }

            return (null, "Fail");
        }

        #endregion

        #region BurnSmartContract
        /// <param name="onNotSent">Told why, in TransactionData.NotSentMessage's words, when the transaction was not sent:
        /// this node's mempool did not take it, so it was not relayed (TransactionData.RelayOwn); null is then returned. One
        /// the mempool took is returned whatever the peers answered.</param>
        public static async Task<Transaction?> BurnSmartContract(SmartContractMain scMain, Action<string>? onNotSent = null)
        {
            Transaction? scTx = null;

            var scst = SmartContractStateTrei.GetSmartContractState(scMain.SmartContractUID);

            if (scst == null)
            {
                return null;
            }

            var account = AccountData.GetSingleAccount(scst.OwnerAddress);
            if (account == null)
            {
                return null;//Minter address is not found
            }

            var scData = SmartContractReaderService.ReadSmartContract(scMain);

            var txData = "";

            if (!string.IsNullOrWhiteSpace(scData.Result.Item1))
            {
                var bytes = Encoding.Unicode.GetBytes(scData.Result.Item1);
                var scBase64 = SmartContractUtility.Compress(bytes).ToBase64();
                var newSCInfo = new[]
                {
                    new { Function = "Burn()", ContractUID = scMain.SmartContractUID, FromAddress = account.Address}
                };

                txData = JsonConvert.SerializeObject(newSCInfo);
            }

            scTx = new Transaction
            {
                Timestamp = TimeUtil.GetTime(),
                FromAddress = account.Address,
                ToAddress = account.Address,
                Amount = 0.0M,
                Fee = 0,
                Nonce = AccountStateTrei.GetNextNonce(account.Address),
                TransactionType = TransactionType.NFT_BURN,
                Data = txData
            };

            scTx.Fee = FeeCalcService.CalculateTXFee(scTx);

            scTx.Build();

            var senderBalance = AccountStateTrei.GetAccountBalance(account.Address);
            if ((scTx.Amount + scTx.Fee) > senderBalance)
            {
                return null;//balance insufficient
            }

            BigInteger b1 = BigInteger.Parse(account.GetKey, NumberStyles.AllowHexSpecifier);//converts hex private key into big int.
            PrivateKey privateKey = new PrivateKey("secp256k1", b1);

            var txHash = scTx.Hash;
            var signature = SignatureService.CreateSignature(txHash, privateKey, account.PublicKey);
            if (signature == "ERROR")
            {
                return null; //TX sig failed
            }

            scTx.Signature = signature; //sigScript  = signature + '.' (this is a split char) + pubKey in Base58 format

            try
            {
                if (scTx.TransactionRating == null)
                {
                    var rating = await TransactionRatingService.GetTransactionRating(scTx);
                    scTx.TransactionRating = rating;
                }

                var result = await TransactionValidatorService.VerifyTX(scTx);
                if (result.Item1 == true)
                {
                    scTx.TransactionStatus = TransactionStatus.Pending;

                    if (await WalletService.SendTransaction(scTx, account) is { } notSent)
                    {
                        SCLogUtility.Log(TransactionData.NotSentMessage(scTx, notSent), "SmartContractService.BurnSmartContract()");
                        onNotSent?.Invoke(TransactionData.NotSentMessage(scTx, notSent));
                        return null;
                    }
                    return scTx;
                }
                else
                {
                    var output = "Fail! Transaction Verify has failed.";
                    SCLogUtility.Log($"Error Evolve Failed TX Verify: {scMain.SmartContractUID}. Result: {result.Item2}", "SmartContractService.BurnSmartContract()");
                    return null;
                }
            }
            catch (Exception ex)
            {                
                Console.WriteLine("Error: {0}", ex.ToString());
                SCLogUtility.Log($"Error Burning Smart Contract: {ex.ToString()}", "SmartContractService.BurnSmartContract()");
            }

            return null;
        }
        #endregion

        #region BurnSmartContract
        /// <param name="onNotSent">Told why, in TransactionData.NotSentMessage's words, when the transaction was not sent:
        /// this node's mempool did not take it, so it was not relayed (TransactionData.RelayOwn); null is then returned. One
        /// the mempool took is returned whatever the peers answered.</param>
        public static async Task<Transaction?> BurnSmartContractBypass(string scUID, Action<string>? onNotSent = null)
        {
            Transaction? scTx = null;

            var scst = SmartContractStateTrei.GetSmartContractState(scUID);

            if (scst == null)
            {
                return null;
            }

            var account = AccountData.GetSingleAccount(scst.OwnerAddress);
            if (account == null)
            {
                return null;//Minter address is not found
            }

            var txData = "";

            var newSCInfo = new[]
            {
                new { Function = "Burn()", ContractUID = scUID, FromAddress = account.Address}
            };

            txData = JsonConvert.SerializeObject(newSCInfo);
            
            scTx = new Transaction
            {
                Timestamp = TimeUtil.GetTime(),
                FromAddress = account.Address,
                ToAddress = account.Address,
                Amount = 0.0M,
                Fee = 0,
                Nonce = AccountStateTrei.GetNextNonce(account.Address),
                TransactionType = TransactionType.NFT_BURN,
                Data = txData
            };

            scTx.Fee = FeeCalcService.CalculateTXFee(scTx);

            scTx.Build();

            var senderBalance = AccountStateTrei.GetAccountBalance(account.Address);
            if ((scTx.Amount + scTx.Fee) > senderBalance)
            {
                return null;//balance insufficient
            }

            BigInteger b1 = BigInteger.Parse(account.GetKey, NumberStyles.AllowHexSpecifier);//converts hex private key into big int.
            PrivateKey privateKey = new PrivateKey("secp256k1", b1);

            var txHash = scTx.Hash;
            var signature = SignatureService.CreateSignature(txHash, privateKey, account.PublicKey);
            if (signature == "ERROR")
            {
                return null; //TX sig failed
            }

            scTx.Signature = signature; //sigScript  = signature + '.' (this is a split char) + pubKey in Base58 format

            try
            {
                if (scTx.TransactionRating == null)
                {
                    var rating = await TransactionRatingService.GetTransactionRating(scTx);
                    scTx.TransactionRating = rating;
                }

                var result = await TransactionValidatorService.VerifyTX(scTx);
                if (result.Item1 == true)
                {
                    scTx.TransactionStatus = TransactionStatus.Pending;

                    if (await WalletService.SendTransaction(scTx, account) is { } notSent)
                    {
                        SCLogUtility.Log(TransactionData.NotSentMessage(scTx, notSent), "SmartContractService.BurnSmartContractBypass()");
                        onNotSent?.Invoke(TransactionData.NotSentMessage(scTx, notSent));
                        return null;
                    }
                    return scTx;
                }
                else
                {
                    var output = "Fail! Transaction Verify has failed.";
                    SCLogUtility.Log($"Error Evolve Failed TX Verify: {scUID}. Result: {result.Item2}", "SmartContractService.BurnSmartContract()");
                    return null;
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("Error: {0}", ex.ToString());
                SCLogUtility.Log($"Error Burning Smart Contract: {ex.ToString()}", "SmartContractService.BurnSmartContract()");
            }

            return null;
        }
        #endregion

        #region EvolveSmartContract
        /// <param name="onNotSent">Told why, in TransactionData.NotSentMessage's words, when the transaction was not sent:
        /// this node's mempool did not take it, so it was not relayed (TransactionData.RelayOwn); null is then returned. One
        /// the mempool took is returned whatever the peers answered.</param>
        public static async Task<Transaction?> EvolveSmartContract(string scUID, string toAddress, Action<string>? onNotSent = null)
        {
            Transaction? scTx = null;

            var smartContractStateTrei = SmartContractStateTrei.GetSmartContractState(scUID);
            if(smartContractStateTrei == null)
            {
                return null;
            }

            //Can't evolve if you are not the minter
            var account = AccountData.GetSingleAccount(smartContractStateTrei.MinterAddress);
            if (account == null)
            {
                return null;//Minter address is not found
            }

            //Can't evolve if the ToAddress does not own contract
            if(toAddress != smartContractStateTrei.OwnerAddress)
            {
                return null;
            }

            var minterAddress = smartContractStateTrei.MinterAddress;
            var evolve = await EvolvingFeature.GetNewEvolveState(smartContractStateTrei.ContractData);
            
            var evolveResult = evolve.Item1;
            if(evolveResult != true)
            {
                return null;
            }

            var evolveData = evolve.Item2;

            var bytes = Encoding.Unicode.GetBytes(evolveData);
            var scBase64 = SmartContractUtility.Compress(bytes).ToBase64();

            var newSCInfo = new[]
            {
                new { Function = "Evolve()", ContractUID = scUID, FromAddress = minterAddress, ToAddress = toAddress, Data = scBase64}
            };

            var txData = JsonConvert.SerializeObject(newSCInfo);
            

            scTx = new Transaction
            {
                Timestamp = TimeUtil.GetTime(),
                FromAddress = minterAddress,
                ToAddress = toAddress,
                Amount = 0.0M,
                Fee = 0,
                Nonce = AccountStateTrei.GetNextNonce(minterAddress),
                TransactionType = TransactionType.NFT_TX,
                Data = txData
            };

            scTx.Fee = FeeCalcService.CalculateTXFee(scTx);

            scTx.Build();

            var senderBalance = AccountStateTrei.GetAccountBalance(account.Address);
            if ((scTx.Amount + scTx.Fee) > senderBalance)
            {
                return null;//balance insufficient
            }

            BigInteger b1 = BigInteger.Parse(account.GetKey, NumberStyles.AllowHexSpecifier);//converts hex private key into big int.
            PrivateKey privateKey = new PrivateKey("secp256k1", b1);

            var txHash = scTx.Hash;
            var signature = SignatureService.CreateSignature(txHash, privateKey, account.PublicKey);
            if (signature == "ERROR")
            {
                return null; //TX sig failed
            }

            scTx.Signature = signature; //sigScript  = signature + '.' (this is a split char) + pubKey in Base58 format

            try
            {
                if (scTx.TransactionRating == null)
                {
                    var rating = await TransactionRatingService.GetTransactionRating(scTx);
                    scTx.TransactionRating = rating;
                }

                var result = await TransactionValidatorService.VerifyTX(scTx);
                if (result.Item1 == true)
                {
                    scTx.TransactionStatus = TransactionStatus.Pending;

                    if (await WalletService.SendTransaction(scTx, account) is { } notSent)
                    {
                        SCLogUtility.Log(TransactionData.NotSentMessage(scTx, notSent), "SmartContractService.EvolveSmartContract()");
                        onNotSent?.Invoke(TransactionData.NotSentMessage(scTx, notSent));
                        return null;
                    }
                    return scTx;
                }
                else
                {
                    var output = "Fail! Transaction Verify has failed.";
                    SCLogUtility.Log($"Error Evolve Failed TX Verify: {scUID}. Result {result.Item2}", "SmartContractService.EvolveSmartContract()");
                    return null;
                }
            }
            catch (Exception ex)
            {                
                Console.WriteLine("Error: {0}", ex.ToString());
                SCLogUtility.Log($"Error Evolving Smart Contract: {ex.ToString()}", "SmartContractService.EvolveSmartContract()");
            }

            return null;
        }

        #endregion

        #region DevolveSmartContract
        /// <param name="onNotSent">Told why, in TransactionData.NotSentMessage's words, when the transaction was not sent:
        /// this node's mempool did not take it, so it was not relayed (TransactionData.RelayOwn); null is then returned. One
        /// the mempool took is returned whatever the peers answered.</param>
        public static async Task<Transaction?> DevolveSmartContract(string scUID, string toAddress, Action<string>? onNotSent = null)
        {
            Transaction? scTx = null;

            var smartContractStateTrei = SmartContractStateTrei.GetSmartContractState(scUID);
            if (smartContractStateTrei == null)
            {
                return null;
            }

            //Can't evolve if you are not the minter
            var account = AccountData.GetSingleAccount(smartContractStateTrei.MinterAddress);
            if (account == null)
            {
                return null;//Minter address is not found
            }

            //Can't evolve if the ToAddress does not own contract
            if (toAddress != smartContractStateTrei.OwnerAddress)
            {
                return null;
            }

            var minterAddress = smartContractStateTrei.MinterAddress;
            var evolve = await EvolvingFeature.GetNewDevolveState(smartContractStateTrei.ContractData);

            var evolveResult = evolve.Item1;
            if (evolveResult != true)
            {
                return null;
            }

            var evolveData = evolve.Item2;

            var bytes = Encoding.Unicode.GetBytes(evolveData);
            var scBase64 = SmartContractUtility.Compress(bytes).ToBase64();

            var newSCInfo = new[]
            {
                new { Function = "Devolve()", ContractUID = scUID, FromAddress = minterAddress, ToAddress = toAddress, Data = scBase64}
            };

            var txData = JsonConvert.SerializeObject(newSCInfo);


            scTx = new Transaction
            {
                Timestamp = TimeUtil.GetTime(),
                FromAddress = minterAddress,
                ToAddress = toAddress,
                Amount = 0.0M,
                Fee = 0,
                Nonce = AccountStateTrei.GetNextNonce(minterAddress),
                TransactionType = TransactionType.NFT_TX,
                Data = txData
            };

            scTx.Fee = FeeCalcService.CalculateTXFee(scTx);

            scTx.Build();

            var senderBalance = AccountStateTrei.GetAccountBalance(account.Address);
            if ((scTx.Amount + scTx.Fee) > senderBalance)
            {
                return null;//balance insufficient
            }

            BigInteger b1 = BigInteger.Parse(account.GetKey, NumberStyles.AllowHexSpecifier);//converts hex private key into big int.
            PrivateKey privateKey = new PrivateKey("secp256k1", b1);

            var txHash = scTx.Hash;
            var signature = SignatureService.CreateSignature(txHash, privateKey, account.PublicKey);
            if (signature == "ERROR")
            {
                return null; //TX sig failed
            }

            scTx.Signature = signature; //sigScript  = signature + '.' (this is a split char) + pubKey in Base58 format

            try
            {
                if (scTx.TransactionRating == null)
                {
                    var rating = await TransactionRatingService.GetTransactionRating(scTx);
                    scTx.TransactionRating = rating;
                }

                var result = await TransactionValidatorService.VerifyTX(scTx);
                if (result.Item1 == true)
                {
                    scTx.TransactionStatus = TransactionStatus.Pending;

                    if (await WalletService.SendTransaction(scTx, account) is { } notSent)
                    {
                        SCLogUtility.Log(TransactionData.NotSentMessage(scTx, notSent), "SmartContractService.DevolveSmartContract()");
                        onNotSent?.Invoke(TransactionData.NotSentMessage(scTx, notSent));
                        return null;
                    }
                    return scTx;
                }
                else
                {
                    var output = "Fail! Transaction Verify has failed.";
                    SCLogUtility.Log($"Error Devolve Failed TX Verify: {scUID}. Result: {result.Item2}", "SmartContractService.DevolveSmartContract()");
                    return null;
                }
            }
            catch (Exception ex)
            {                
                Console.WriteLine("Error: {0}", ex.ToString());
                SCLogUtility.Log($"Error Burning Smart Contract: {ex.ToString()}", "SmartContractService.DevolveSmartContract()");
            }

            return null;
        }

        #endregion

        #region ChangeEvolveStateSpecific
        /// <param name="onNotSent">Told why, in TransactionData.NotSentMessage's words, when the transaction was not sent:
        /// this node's mempool did not take it, so it was not relayed (TransactionData.RelayOwn); null is then returned. One
        /// the mempool took is returned whatever the peers answered.</param>
        public static async Task<Transaction?> ChangeEvolveStateSpecific(string scUID, string toAddress, int evoState, Action<string>? onNotSent = null)
        {
            Transaction? scTx = null;

            var smartContractStateTrei = SmartContractStateTrei.GetSmartContractState(scUID);
            if (smartContractStateTrei == null)
            {
                return null;
            }

            //Can't evolve if you are not the minter
            var account = AccountData.GetSingleAccount(smartContractStateTrei.MinterAddress);
            if (account == null)
            {
                return null;//Minter address is not found
            }

            //Can't evolve if the ToAddress does not own contract
            if (toAddress != smartContractStateTrei.OwnerAddress)
            {
                return null;
            }

            var minterAddress = smartContractStateTrei.MinterAddress;
            var evolve = await EvolvingFeature.GetNewSpecificState(smartContractStateTrei.ContractData, evoState);

            var evolveResult = evolve.Item1;
            if (evolveResult != true)
            {
                return null;
            }

            var evolveData = evolve.Item2;

            var bytes = Encoding.Unicode.GetBytes(evolveData);
            var scBase64 = SmartContractUtility.Compress(bytes).ToBase64();

            var newSCInfo = new[]
            {
                new { Function = "ChangeEvolveStateSpecific()", ContractUID = scUID, FromAddress = minterAddress, ToAddress = toAddress, NewEvoState = evoState, Data = scBase64}
            };

            var txData = JsonConvert.SerializeObject(newSCInfo);


            scTx = new Transaction
            {
                Timestamp = TimeUtil.GetTime(),
                FromAddress = minterAddress,
                ToAddress = toAddress,
                Amount = 0.0M,
                Fee = 0,
                Nonce = AccountStateTrei.GetNextNonce(minterAddress),
                TransactionType = TransactionType.NFT_TX,
                Data = txData
            };

            scTx.Fee = FeeCalcService.CalculateTXFee(scTx);

            scTx.Build();

            var senderBalance = AccountStateTrei.GetAccountBalance(account.Address);
            if ((scTx.Amount + scTx.Fee) > senderBalance)
            {
                return null;//balance insufficient
            }

            BigInteger b1 = BigInteger.Parse(account.GetKey, NumberStyles.AllowHexSpecifier);//converts hex private key into big int.
            PrivateKey privateKey = new PrivateKey("secp256k1", b1);

            var txHash = scTx.Hash;
            var signature = SignatureService.CreateSignature(txHash, privateKey, account.PublicKey);
            if (signature == "ERROR")
            {
                return null; //TX sig failed
            }

            scTx.Signature = signature; //sigScript  = signature + '.' (this is a split char) + pubKey in Base58 format

            try
            {
                if (scTx.TransactionRating == null)
                {
                    var rating = await TransactionRatingService.GetTransactionRating(scTx);
                    scTx.TransactionRating = rating;
                }

                var result = await TransactionValidatorService.VerifyTX(scTx);
                if (result.Item1 == true)
                {
                    scTx.TransactionStatus = TransactionStatus.Pending;

                    if (await WalletService.SendTransaction(scTx, account) is { } notSent)
                    {
                        SCLogUtility.Log(TransactionData.NotSentMessage(scTx, notSent), "SmartContractService.ChangeEvolveStateSpecific()");
                        onNotSent?.Invoke(TransactionData.NotSentMessage(scTx, notSent));
                        return null;
                    }
                    return scTx;
                }
                else
                {
                    var output = "Fail! Transaction Verify has failed.";
                    SCLogUtility.Log($"Error Evo Specific Failed TX Verify: {scUID}. Result: {result.Item2}", "SmartContractService.ChangeEvolveStateSpecific()");
                    return null;
                }
            }
            catch (Exception ex)
            {                
                Console.WriteLine("Error: {0}", ex.ToString());
                SCLogUtility.Log($"Error Evo Specific Smart Contract: {ex.ToString()}", "SmartContractService.ChangeEvolveStateSpecific()");
            }

            return null;
        }

        #endregion

        #region Start Sale Smart Contract Shop
        public static async Task<Transaction?> StartSaleSmartContractTX(string scUID, string toAddress, decimal amountSoldFor, Listing listing, Bid bid)
        {
            Transaction? scTx = null;

            var smartContractStateTrei = SmartContractStateTrei.GetSmartContractState(scUID);

            SCLogUtility.Log("1", "SmartContractService.StartSaleSmartContractTX");

            if (smartContractStateTrei == null) return null;

            SCLogUtility.Log("2", "SmartContractService.StartSaleSmartContractTX");

            var scMain = SmartContractMain.ReadStored(smartContractStateTrei);

            if(scMain == null) return null;

            SCLogUtility.Log("3", "SmartContractService.StartSaleSmartContractTX");

            var account = AccountData.GetSingleAccount(smartContractStateTrei.OwnerAddress);
            if (account == null) return null;//Owner address not found.

            SCLogUtility.Log("4", "SmartContractService.StartSaleSmartContractTX");

            var keyToSign = listing.PurchaseKey;

            if (!Globals.Beacon.Values.Where(x => x.IsConnected).Any())
            {
                var beaconConnectionResult = await BeaconUtility.EstablishBeaconConnection(true, false);
                if (!beaconConnectionResult)
                {
                    SCLogUtility.Log("Error - You failed to connect to any beacons.", "SmartContratService.StartSaleSmartContractTX()");
                    return null;
                }
            }
            var connectedBeacon = Globals.Beacon.Values.Where(x => x.IsConnected).FirstOrDefault();
            if (connectedBeacon == null)
            {
                SCLogUtility.Log("Error - You have lost connection to beacons. Please attempt to resend.", "SmartContratService.StartSaleSmartContractTX()");
                return null;
            }

            var txData = JsonConvert.SerializeObject(new { Function = "Sale_Start()", ContractUID = scUID, NextOwner = toAddress, SoldFor = amountSoldFor, KeySign = keyToSign, bid.BidSignature, Locators = connectedBeacon.Beacons.BeaconLocator });

            scTx = new Transaction
            {
                Timestamp = TimeUtil.GetTime(),
                FromAddress = account.Address,
                ToAddress = toAddress,
                Amount = 0.0M,
                Fee = 0,
                Nonce = AccountStateTrei.GetNextNonce(account.Address),
                TransactionType = TransactionType.NFT_SALE,
                Data = txData
            };

            scTx.Fee = FeeCalcService.CalculateTXFee(scTx);

            scTx.Build();

            var senderBalance = AccountStateTrei.GetAccountBalance(account.Address);

            SCLogUtility.Log("5", "SmartContractService.StartSaleSmartContractTX");
            if ((scTx.Amount + scTx.Fee) > senderBalance) return null;//balance insufficient
            SCLogUtility.Log("6", "SmartContractService.StartSaleSmartContractTX");
            var privateKey = account.GetPrivKey;

            if(privateKey == null) return null;

            SCLogUtility.Log("7", "SmartContractService.StartSaleSmartContractTX");
            var txHash = scTx.Hash;
            var signature = SignatureService.CreateSignature(txHash, privateKey, account.PublicKey);
            if (signature == "ERROR") return null; //TX sig failed
            SCLogUtility.Log("8", "SmartContractService.StartSaleSmartContractTX");
            scTx.Signature = signature;

            try
            {
                if (scTx.TransactionRating == null)
                {
                    var rating = await TransactionRatingService.GetTransactionRating(scTx);
                    scTx.TransactionRating = rating;
                }

                var result = await TransactionValidatorService.VerifyTX(scTx);

                if(!result.Item1)
                    SCLogUtility.Log($"Failed TX Verify. Reason: {result.Item2}", "SmartContractService.StartSaleSmartContractTX");

                if (!result.Item1) return null;

                SCLogUtility.Log("9", "SmartContractService.StartSaleSmartContractTX");

                if (!Globals.Beacons.Any())
                {
                    SCLogUtility.Log("Error - You do not have any beacons stored.", "SmartContratService.StartSaleSmartContractTX()");
                    return null;
                }
                else
                {
                    
                    toAddress = toAddress.Replace(" ", "").ToAddressNormalize();
                    var localAddress = AccountData.GetSingleAccount(toAddress);

                    var assets = await NFTAssetFileUtility.GetAssetListFromSmartContract(scMain);
                    var md5List = await MD5Utility.GetMD5FromSmartContract(scMain);

                    SCLogUtility.Log($"Sending the following assets for upload: {md5List}", "SmartContratService.StartSaleSmartContractTX()");

                    bool burResult = false;
                    if (localAddress == null)
                    {
                        burResult = await P2PClient.BeaconUploadRequest(connectedBeacon, assets, scMain.SmartContractUID, toAddress, md5List).WaitAsync(new TimeSpan(0, 0, 10));
                        SCLogUtility.Log($"NFT Beacon Upload Request Completed. SCUID: {scMain.SmartContractUID}", "SmartContratService.StartSaleSmartContractTX()");
                    }
                    else
                    {
                        burResult = true;
                    }

                    if (burResult == true)
                    {
                        var aqResult = AssetQueue.CreateAssetQueueItem(scMain.SmartContractUID, toAddress, connectedBeacon.Beacons.BeaconLocator, md5List, assets,
                            AssetQueue.TransferType.Upload);
                        SCLogUtility.Log($"NFT Asset Queue Items Completed. SCUID: {scMain.SmartContractUID}", "SmartContratService.StartSaleSmartContractTX()");

                        if (aqResult)
                        {
                            //_ = Task.Run(() => SendBeaconAssetsFromSale(scMain, toAddress, connectedBeacon, md5List));
                            bool beaconSendFinalResult = true;
                            if (assets.Count() > 0)
                            {
                                SCLogUtility.Log($"NFT Asset Transfer Beginning for: {scMain.SmartContractUID}. Assets: {assets}", "SCV1Controller.TransferNFT()");
                                foreach (var asset in assets)
                                {
                                    var sendResult = await BeaconUtility.SendAssets_New(scMain.SmartContractUID, asset, connectedBeacon.Beacons.BeaconLocator);
                                    if (!sendResult)
                                        beaconSendFinalResult = false;
                                }

                                connectedBeacon.Uploading = false;
                                Globals.Beacon[connectedBeacon.IPAddress] = connectedBeacon;

                                SCLogUtility.Log($"NFT Asset Transfer Done for: {scMain.SmartContractUID}.", "SCV1Controller.TransferNFT()");
                            }

                            if (beaconSendFinalResult)
                            {
                                scTx.TransactionStatus = TransactionStatus.Pending;

                                // Recorded as sent once it waits in this node's mempool, so no second one is made beside it, and as
                                // complete only when a peer took it. One no peer took is settled later, when it is mined or has left
                                // the mempool (AuctionEngine.SettleWaitingSales).
                                var notSent = await WalletService.SendTransaction(scTx, account, pooled: () =>
                                {
                                    if (listing == null) return;
                                    listing.IsSaleTXSent = true;
                                    listing.SaleTXHash = scTx.Hash;
                                    _ = Listing.SaveListing(listing);
                                });
                                if (notSent != null)
                                {
                                    // Nothing was sent: the listing stays as it is, and the shop makes the sale again.
                                    DropQueuedUpload(scMain.SmartContractUID);
                                    SCLogUtility.Log(TransactionData.NotSentMessage(scTx, notSent), "SmartContractService.StartSaleSmartContractTX()");
                                    return null;
                                }
                                if (listing != null && TransactionData.NotRelayedNoteFor(scTx.Hash) == null)
                                {
                                    listing.IsSaleComplete = true;
                                    _ = Listing.SaveListing(listing);
                                }

                                return scTx;
                            }
                            else
                            {
                                SCLogUtility.Log($"Failed to upload to Beacon - TX terminated. Data: scUID: {scMain.SmartContractUID} | toAddres: {toAddress} | Locator: {connectedBeacon.Beacons.BeaconLocator} | MD5List: {md5List}", "SmartContractService.StartSaleSmartContractTX()");
                                DropQueuedUpload(scMain.SmartContractUID);
                                return null;
                            }
                        }
                        else
                        {
                            SCLogUtility.Log($"Failed to add upload to Asset Queue - TX terminated. Data: scUID: {scMain.SmartContractUID} | toAddres: {toAddress} | Locator: {connectedBeacon.Beacons.BeaconLocator} | MD5List: {md5List}", "SmartContratService.StartSaleSmartContractTX()");
                            return null;
                        }
                    }
                    else
                    {
                        SCLogUtility.Log($"Beacon upload failed. Result was : {burResult}", "SmartContratService.StartSaleSmartContractTX()");
                    }
                }
            }
            catch { SCLogUtility.Log("10", "SmartContractService.StartSaleSmartContractTX"); }
            SCLogUtility.Log("11", "SmartContractService.StartSaleSmartContractTX");
            if (listing != null)
            {
                listing.SaleHasFailed = true; // not complete: RetrySale takes it up again
                _ = Listing.SaveListing(listing);
            }
            return null;
        }
        #endregion

        #region Complete Sale Smart Contract

        /// <param name="expectedBuyer">For an automatic completion: the local account whose bid was checked. The account charged is
        /// the next owner the contract state names now, which a competing Sale_Start can have changed since the check.</param>
        public static async Task<(Transaction?, string)> CompleteSaleSmartContractTX(string scUID, string toAddress, decimal amountSoldFor, string keySign, string? expectedBuyer = null)
        {
            Transaction? scTx = null;
            bool isRoyalty = false;
            decimal royaltyAmount = 0.0M;
            string royaltyPayTo = "";
            List<Transaction> scTxList = new List<Transaction>(); 

            var smartContractStateTrei = SmartContractStateTrei.GetSmartContractState(scUID);
            if (smartContractStateTrei == null) 
                return (null, $"Could not find State record for smart contract: {scUID}");

            if(smartContractStateTrei.NextOwner == null) 
                return (null, "There was no next owner identified on the state trei level.");

            if (expectedBuyer != null && !string.Equals(smartContractStateTrei.NextOwner, expectedBuyer, StringComparison.Ordinal))
                return (null, $"The sale now names {smartContractStateTrei.NextOwner} as next owner, not {expectedBuyer} whose bid was checked; not completing it automatically.");

            var account = AccountData.GetSingleAccount(smartContractStateTrei.NextOwner);
            if (account == null) 
                return (null, $"Next owner is {smartContractStateTrei.NextOwner}, but this account was not found within your wallet.");//Owner address not found.

            var senderBalance = AccountStateTrei.GetAccountBalance(account.Address);

            var privateKey = account.GetPrivKey;

            try
            {
                var scMain = SmartContractMain.ReadStored(smartContractStateTrei);
                if (scMain.Features != null)
                {
                    var royalty = scMain.Features?.Where(x => x.FeatureName == FeatureName.Royalty).FirstOrDefault();
                    if (royalty != null)
                    {
                        //calc royalty
                        var royaltyDetails = (RoyaltyFeature)royalty.FeatureFeatures;
                        isRoyalty = true;
                        royaltyAmount = royaltyDetails.RoyaltyAmount;
                        royaltyPayTo = royaltyDetails.RoyaltyPayToAddress;

                        var royaltyRBX = amountSoldFor * royaltyAmount;
                        var saleRBXLessRoyalty = amountSoldFor - royaltyRBX;

                        var payRoyaltyOff = amountSoldFor - (saleRBXLessRoyalty + royaltyRBX) > 1.0M ? false : true;
                        if(!payRoyaltyOff)
                            return (null, $"The Royalty VS amount being paid is not settling. Please verify all things are correct. Royalty % {royaltyAmount}.  Amount Sold For: {amountSoldFor}. Royalty Due: {royaltyRBX}. Sale less the royalty {saleRBXLessRoyalty}");

                        Transaction scSaleTx = new Transaction
                        {
                            Timestamp = TimeUtil.GetTime(),
                            FromAddress = account.Address,
                            ToAddress = toAddress,
                            Amount = LedgerIntegrityRules.SpellForNextBlock(saleRBXLessRoyalty, legacy: saleRBXLessRoyalty),
                            Fee = 0,
                            Nonce = AccountStateTrei.GetNextNonce(account.Address),
                            TransactionType = TransactionType.NFT_SALE,
                            Data = JsonConvert.SerializeObject(new { Function = "Sale_Complete()", ContractUID = scUID, Royalty = true, RoyaltyAmount = royaltyRBX, RoyaltyPaidTo = royaltyPayTo, TXNum = "1/2" })
                        };

                        scSaleTx.Fee = FeeCalcService.CalculateTXFee(scSaleTx);

                        scSaleTx.Build();

                        if ((scSaleTx.Amount + scSaleTx.Fee) > senderBalance)
                            return (null, "Amount exceeds balance.");//balance insufficient

                        if (privateKey == null)
                            return (null, "Private key was null.");

                        var txHashRoyaltyPay = scSaleTx.Hash;
                        var signatureRoyaltyPay = SignatureService.CreateSignature(txHashRoyaltyPay, privateKey, account.PublicKey);
                        if (signatureRoyaltyPay == "ERROR")
                            return (null, "Failed to create signature."); //TX sig failed

                        scSaleTx.Signature = signatureRoyaltyPay;

                        if (scSaleTx.TransactionRating == null)
                        {
                            var rating = await TransactionRatingService.GetTransactionRating(scSaleTx);
                            scSaleTx.TransactionRating = rating;
                        }

                        scTxList.Add(scSaleTx);

                        Transaction scRoyaltyTx = new Transaction
                        {
                            Timestamp = TimeUtil.GetTime(),
                            FromAddress = account.Address,
                            ToAddress = royaltyPayTo,
                            Amount = LedgerIntegrityRules.SpellForNextBlock(royaltyRBX, legacy: royaltyRBX),
                            Fee = 0,
                            Nonce = AccountStateTrei.GetNextNonce(account.Address),
                            TransactionType = TransactionType.NFT_SALE,
                            Data = JsonConvert.SerializeObject(new { Function = "Sale_Complete()", ContractUID = scUID, Royalty = true, TXNum = "2/2" })
                        };

                        scRoyaltyTx.Fee = FeeCalcService.CalculateTXFee(scRoyaltyTx);

                        scRoyaltyTx.Build();

                        if ((scRoyaltyTx.Amount + scRoyaltyTx.Fee) > senderBalance)
                            return (null, "Amount exceeds balance.");//balance insufficient

                        if (privateKey == null)
                            return (null, "Private key was null.");

                        var txHashRoyalty = scRoyaltyTx.Hash;
                        var signatureRoyalty = SignatureService.CreateSignature(txHashRoyalty, privateKey, account.PublicKey);
                        if (signatureRoyalty == "ERROR")
                            return (null, "Failed to create signature."); //TX sig failed

                        scRoyaltyTx.Signature = signatureRoyalty;

                        if (scRoyaltyTx.TransactionRating == null)
                        {
                            var rating = await TransactionRatingService.GetTransactionRating(scRoyaltyTx);
                            scRoyaltyTx.TransactionRating = rating;
                        }

                        scTxList.Add(scRoyaltyTx);
                    }
                    else
                    {
                        Transaction scSaleTx = new Transaction
                        {
                            Timestamp = TimeUtil.GetTime(),
                            FromAddress = account.Address,
                            ToAddress = toAddress,
                            Amount = LedgerIntegrityRules.SpellForNextBlock(amountSoldFor, legacy: amountSoldFor),
                            Fee = 0,
                            Nonce = AccountStateTrei.GetNextNonce(account.Address),
                            TransactionType = TransactionType.NFT_SALE,
                            Data = JsonConvert.SerializeObject(new { Function = "Sale_Complete()", ContractUID = scUID })
                        };

                        scSaleTx.Fee = FeeCalcService.CalculateTXFee(scSaleTx);

                        scSaleTx.Build();

                        if ((scSaleTx.Amount + scSaleTx.Fee) > senderBalance)
                            return (null, "Amount exceeds balance.");//balance insufficient

                        if (privateKey == null)
                            return (null, "Private key was null.");

                        var txHashNoRoyalty = scSaleTx.Hash;
                        var signatureNoRoyalty = SignatureService.CreateSignature(txHashNoRoyalty, privateKey, account.PublicKey);
                        if (signatureNoRoyalty == "ERROR")
                            return (null, "Failed to create signature."); //TX sig failed

                        scSaleTx.Signature = signatureNoRoyalty;

                        if (scSaleTx.TransactionRating == null)
                        {
                            var rating = await TransactionRatingService.GetTransactionRating(scSaleTx);
                            scSaleTx.TransactionRating = rating;
                        }

                        scTxList.Add(scSaleTx);
                    }
                }
                else
                {
                    Transaction scSaleTx = new Transaction
                    {
                        Timestamp = TimeUtil.GetTime(),
                        FromAddress = account.Address,
                        ToAddress = toAddress,
                        Amount = LedgerIntegrityRules.SpellForNextBlock(amountSoldFor, legacy: amountSoldFor),
                        Fee = 0,
                        Nonce = AccountStateTrei.GetNextNonce(account.Address),
                        TransactionType = TransactionType.NFT_SALE,
                        Data = JsonConvert.SerializeObject(new { Function = "Sale_Complete()", ContractUID = scUID })
                    };

                    scSaleTx.Fee = FeeCalcService.CalculateTXFee(scSaleTx);

                    scSaleTx.Build();

                    if ((scSaleTx.Amount + scSaleTx.Fee) > senderBalance)
                        return (null, "Amount exceeds balance.");//balance insufficient

                    if (privateKey == null)
                        return (null, "Private key was null.");

                    var txHashNoRoyalty = scSaleTx.Hash;
                    var signatureNoRoyalty = SignatureService.CreateSignature(txHashNoRoyalty, privateKey, account.PublicKey);
                    if (signatureNoRoyalty == "ERROR")
                        return (null, "Failed to create signature."); //TX sig failed

                    scSaleTx.Signature = signatureNoRoyalty;

                    if (scSaleTx.TransactionRating == null)
                    {
                        var rating = await TransactionRatingService.GetTransactionRating(scSaleTx);
                        scSaleTx.TransactionRating = rating;
                    }

                    scTxList.Add(scSaleTx);
                }
            }
            catch(Exception ex)
            { 
                return (null, $"Unknown error decompiling SC. Error: {ApiErrorText.For(ex)}");
            }
            
            var txData = JsonConvert.SerializeObject(new { Function = "Sale_Complete()", ContractUID = scUID, Royalty = isRoyalty, RoyaltyAmount = royaltyAmount, RoyaltyPayTo = royaltyPayTo, Transactions = scTxList, KeySign = keySign });

            scTx = new Transaction
            {
                Timestamp = TimeUtil.GetTime(),
                FromAddress = account.Address,
                ToAddress = toAddress,
                Amount = 0.0M,
                Fee = 0,
                Nonce = AccountStateTrei.GetNextNonce(account.Address),
                TransactionType = TransactionType.NFT_SALE,
                Data = txData
            };

            scTx.Fee = FeeCalcService.CalculateTXFee(scTx);

            scTx.Build();

            if ((scTx.Amount + scTx.Fee + scTxList.Select(x => x.Amount + x.Fee).Sum()) > senderBalance)  // not sure about this... double check.
                return (null, "Amount exceeds balance.");//balance insufficient

            if (privateKey == null) 
                return (null, "Private key was null.");

            var txHash = scTx.Hash;
            var signature = SignatureService.CreateSignature(txHash, privateKey, account.PublicKey);
            if (signature == "ERROR") 
                return (null, "Failed to create signature."); //TX sig failed

            scTx.Signature = signature;

            // This wallet's bid is used once it pays it, by hand as automatically (the automatic path marks it first too):
            // a burned and re-minted UID clears the chain's purchase keys, so the same bid signature verifies again in a
            // new sale start, and a bid still marked unused would be paid automatically a second time.
            Bid.MarkAutoCompleted(account.Address, keySign, scUID);

            try
            {
                if (scTx.TransactionRating == null)
                {
                    var rating = await TransactionRatingService.GetTransactionRating(scTx);
                    scTx.TransactionRating = rating;
                }

                var result = await TransactionValidatorService.VerifyTX(scTx);

                if (!result.Item1) 
                    return (null, $"Transaction failed to verify. Reason: {result.Item2}");

                scTx.TransactionStatus = TransactionStatus.Pending;

                var specialAmount = scTx.Amount + scTx.Fee + scTxList.Select(x => x.Amount + x.Fee).Sum();

                if (await WalletService.SendTransaction(scTx, account, specialAmount) is { } notSent)
                    return (null, TransactionData.NotSentMessage(scTx, notSent));

                return (scTx, "TX Sent to Mempool");
            }
            catch { }

            return (null, "Fail");
        }

        #endregion

        #region Cancel NFT Sale TX
        public static async Task<(Transaction?, string)> CancelNFTSaleTX(SmartContractMain scMain, string scUID, string toAddress, string purchaseKey)
        {
            Transaction? scTx = null;

            var smartContractStateTrei = SmartContractStateTrei.GetSmartContractState(scUID);

            if (smartContractStateTrei == null) return (null , "Could not find state record for NFT.");

            if (scMain == null) return (null, "Smart Contract Main was null.");

            var account = AccountData.GetSingleAccount(smartContractStateTrei.OwnerAddress);
            if (account == null) return (null, "Owner of this NFT was not found locally.");//Owner address not found.

            var keyToSign = purchaseKey;

            var txData = JsonConvert.SerializeObject(new { Function = "Sale_Cancel()", ContractUID = scUID, KeySign = keyToSign });

            scTx = new Transaction
            {
                Timestamp = TimeUtil.GetTime(),
                FromAddress = account.Address,
                ToAddress = toAddress,
                Amount = 0.0M,
                Fee = 0,
                Nonce = AccountStateTrei.GetNextNonce(account.Address),
                TransactionType = TransactionType.NFT_SALE,
                Data = txData
            };

            scTx.Fee = FeeCalcService.CalculateTXFee(scTx);

            scTx.Build();

            var senderBalance = AccountStateTrei.GetAccountBalance(account.Address);

            if ((scTx.Amount + scTx.Fee) > senderBalance) return (null, "Insufficient balance to send.");//balance insufficient

            var privateKey = account.GetPrivKey;

            if (privateKey == null) return (null, "Could not find private key.");

            var txHash = scTx.Hash;
            var signature = SignatureService.CreateSignature(txHash, privateKey, account.PublicKey);
            if (signature == "ERROR") return (null, "Signature failed."); //TX sig failed
            scTx.Signature = signature;

            try
            {
                if (scTx.TransactionRating == null)
                {
                    var rating = await TransactionRatingService.GetTransactionRating(scTx);
                    scTx.TransactionRating = rating;
                }

                var result = await TransactionValidatorService.VerifyTX(scTx);

                if (!result.Item1)
                    SCLogUtility.Log($"Failed TX Verify. Reason: {result.Item2}", "SmartContractService.CancelNFTSaleTX()");

                if (!result.Item1) return (null, $"Transaction failed to verify. Reason: {result.Item2}");

                scTx.TransactionStatus = TransactionStatus.Pending;

                if (await WalletService.SendTransaction(scTx, account) is { } notSent)
                    return (null, TransactionData.NotSentMessage(scTx, notSent));

                return (scTx, $"Success! Tx Hash: {txHash}");
            }
            catch(Exception ex)
            {
                return (null, $"Unknown Error Occurred. Error: {ApiErrorText.For(ex)}");
            }
        }

        #endregion
    }
}
