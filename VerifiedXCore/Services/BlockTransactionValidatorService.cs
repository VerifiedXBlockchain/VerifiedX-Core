using Newtonsoft.Json.Linq;
using Newtonsoft.Json;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Models.DST;
using VerifiedXCore.Models.SmartContracts;
using VerifiedXCore.Utilities;
using System.Security.Principal;
using System;
using System.Xml.Linq;
using Spectre.Console;
using VerifiedXCore.Bitcoin.Models;

namespace VerifiedXCore.Services
{
    public class BlockTransactionValidatorService
    {
        #region Process Incoming (to) Transactions
        public static async Task ProcessIncomingTransactions(Transaction tx, Account account, long blockHeight)
        {
            if (tx.TransactionType == TransactionType.TX)
            {
                var isReserveSend = tx.FromAddress.StartsWith("xRBX") ? true : false;

                AccountData.UpdateLocalBalanceAdd(tx.ToAddress, tx.Amount, isReserveSend);

                var fromAccount = AccountData.GetSingleAccount(tx.FromAddress);
                var fromAccountReserve = ReserveAccount.GetReserveAccountSingle(tx.FromAddress);
                
                var status = tx.FromAddress.StartsWith("xRBX") ? TransactionStatus.Reserved : TransactionStatus.Success;
                if(fromAccount == null && fromAccountReserve == null)
                {
                    TransactionData.UpdateTxStatusAndHeight(tx, status, blockHeight, false);
                }
                else
                {
                    //same wallet TX detected. This will ensure the To TX is also added.
                    TransactionData.UpdateTxStatusAndHeight(tx, status, blockHeight, true);
                }
                
            }
            if (tx.TransactionType == TransactionType.NFT_TX || 
                tx.TransactionType == TransactionType.FTKN_TX ||
                tx.TransactionType == TransactionType.TKNZ_TX ||
                tx.TransactionType == TransactionType.SC_TX)
            {
                string scUID = "";
                string function = "";
                bool skip = false;
                bool isToken = false;
                JToken? scData = null;
                JArray? scDataArray = null;
                try
                {
                    scDataArray = JsonConvert.DeserializeObject<JArray>(tx.Data);
                    scData = scDataArray[0];
                    skip = true;
                }
                catch { }

                try
                {
                    if (!skip)
                    {
                        var jobj = JObject.Parse(tx.Data);
                        function = jobj["Function"]?.ToObject<string?>();
                        isToken = true;
                    }
                }
                catch { }

                if (scDataArray != null && skip)
                {
                    scData = scDataArray[0];
                    if (scData != null)
                    {
                        function = (string?)scData["Function"];
                        if (!string.IsNullOrWhiteSpace(function))
                        {
                            if (function == "Transfer()")
                            {
                                var txdata = TransactionData.GetAll();
                                // Reserve-origin transfers are held for the 24h unlock window —
                                // show Reserved; the finalize/callback tails flip the status.
                                tx.TransactionStatus = tx.FromAddress.StartsWith("xRBX") ? TransactionStatus.Reserved : TransactionStatus.Success;
                                txdata.InsertSafe(tx);
                            }
                            if (function == "TransferCoin()")
                            {
                                var txdata = TransactionData.GetAll();
                                tx.TransactionStatus = TransactionStatus.Success;
                                txdata.InsertSafe(tx);
                            }
                        }
                    }
                }

                if(isToken && !skip)
                {
                    if (function == "TokenTransfer()")
                    {
                        var txdata = TransactionData.GetAll();
                        tx.TransactionStatus = TransactionStatus.Success;
                        txdata.InsertSafe(tx);
                    }

                    if (function == "TokenContractOwnerChange()")
                    {
                        var txdata = TransactionData.GetAll();
                        tx.TransactionStatus = TransactionStatus.Success;
                        txdata.InsertSafe(tx);
                    }

                    if (function == "TokenVoteTopicCast()")
                    {
                        var jobj = JObject.Parse(tx.Data);
                        scUID = jobj["ContractUID"]?.ToObject<string?>();
                        var topicUID = jobj["TopicUID"]?.ToObject<string?>();
                        var voteType = jobj["VoteType"]?.ToObject<VoteType?>();

                        //var vote = new TokenVote
                        //{
                        //    Address = tx.FromAddress,
                        //    BlockHeight = blockHeight,
                        //    TopicUID = topicUID,
                        //    TransactionHash = tx.Hash,
                        //    VoteType = voteType.Value,
                        //    SmartContractUID = scUID
                        //};

                        //TokenVote.SaveVote(vote);
                    }
                }

            }
            if (tx.TransactionType == TransactionType.NFT_SALE)
            {
                var jobj = JObject.Parse(tx.Data);
                if (jobj != null)
                {
                    var function = jobj["Function"]?.ToObject<string?>();

                    if (!string.IsNullOrWhiteSpace(function))
                    {
                        if (function == "Sale_Start()")
                        {
                            var txdata = TransactionData.GetAll();
                            tx.TransactionStatus = TransactionStatus.Success;
                            txdata.InsertSafe(tx);

                            var scUID = jobj["ContractUID"]?.ToObject<string?>();
                            var toAddress = jobj["NextOwner"]?.ToObject<string?>();
                            var keySign = jobj["KeySign"]?.ToObject<string?>();
                            var amountSoldFor = jobj["SoldFor"]?.ToObject<decimal?>();

                            // Fund-loss audit item 5: only a sale this wallet actually bid on is completed from its balance.
                            // A Sale_Start that got past the bid signature (the "manual" bypass, or a bid signature replayed
                            // from another listing) names this wallet as the buyer; without a matching local bid it is ignored.
                            // Only a fresh Sale_Start: a wallet catching up met old ones, judged them by the state of
                            // their block and paid now, though the seller had since cancelled, emptied the vault and
                            // started the sale again under the same bid (fifth review, round 31).
                            if (amountSoldFor.HasValue && Math.Abs(TimeUtil.GetTime() - tx.Timestamp) > 600)
                            {
                                SCLogUtility.Log($"Incoming Sale_Start for {scUID} is from {tx.Timestamp}, not now; not completing the sale automatically.", "BlockTransactionValidatorService.ProcessIncomingTransactions()");
                            }
                            else if (amountSoldFor.HasValue && Bid.HasLocalSentBid(toAddress ?? account.Address, keySign, amountSoldFor.Value, scUID)
                                && Bid.VaultShrankSinceBid(toAddress ?? account.Address, keySign, scUID) is { } shrank)
                            {
                                // A watched vault whose owner balance fell since the bid (round 30): not paid for automatically.
                                SCLogUtility.Log($"Incoming Sale_Start for {scUID}: {shrank}", "BlockTransactionValidatorService.ProcessIncomingTransactions()");
                            }
                            else if (amountSoldFor.HasValue && Bid.HasLocalSentBid(toAddress ?? account.Address, keySign, amountSoldFor.Value, scUID)
                                && Bid.ContentChangedSinceBid(toAddress ?? account.Address, keySign, scUID) is { } changed)
                            {
                                // The asset is not the one bid on (an Update() since the bid): not paid for automatically.
                                SCLogUtility.Log($"Incoming Sale_Start for {scUID}: {changed}", "BlockTransactionValidatorService.ProcessIncomingTransactions()");
                            }
                            else if (amountSoldFor.HasValue && Bid.HasLocalSentBid(toAddress ?? account.Address, keySign, amountSoldFor.Value, scUID))
                            {
                                //if you have a bid or buy now this should auto start the process.
                                // Marked first: the bid then pays automatically once; a later Sale_Start under the same
                                // signature (after a cancel) is left for the owner to complete by hand.
                                Bid.MarkAutoCompleted(toAddress ?? account.Address, keySign, scUID);
                                _ = SmartContractService.CompleteSaleSmartContractTX(scUID, tx.FromAddress, amountSoldFor.Value, keySign, expectedBuyer: toAddress ?? account.Address);
                            }
                            else
                            {
                                SCLogUtility.Log($"Incoming Sale_Start for {scUID} names {toAddress} as buyer for {amountSoldFor} with purchase key {keySign}, but this wallet placed no such bid; not completing the sale.", "BlockTransactionValidatorService.ProcessIncomingTransactions()");
                            }
                        }

                        if(function == "Sale_Complete()")
                        {
                            var txdata = TransactionData.GetAll();
                            tx.TransactionStatus = TransactionStatus.Success;
                            txdata.InsertSafe(tx);

                            AccountData.UpdateLocalBalanceAdd(tx.ToAddress, tx.Amount, false);
                        }

                        if(function == "M_Sale_Start()")
                        {
                            var txdata = TransactionData.GetAll();
                            tx.TransactionStatus = TransactionStatus.Success;
                            txdata.InsertSafe(tx);
                        }

                        if (function == "M_Sale_Complete()")
                        {
                            var txdata = TransactionData.GetAll();
                            tx.TransactionStatus = TransactionStatus.Success;
                            txdata.InsertSafe(tx);

                            AccountData.UpdateLocalBalanceAdd(tx.ToAddress, tx.Amount, false);
                        }
                    }
                    
                }
            }
            if (Globals.IsChainSynced == true)//this is here so someone doesn't get spammed with API calls when starting wallet or syncing
            {
                //Call out to custom URL from config file with TX details
                if (!string.IsNullOrWhiteSpace(Globals.APICallURL))
                {
                    APICallURLService.CallURL(tx);
                }
            }
            if (tx.TransactionType != TransactionType.TX)
            {
                if(!Globals.IgnoreIncomingNFTs)
                {
                    if (tx.TransactionType == TransactionType.NFT_MINT || 
                        tx.TransactionType == TransactionType.FTKN_MINT || 
                        tx.TransactionType == TransactionType.TKNZ_MINT ||
                        tx.TransactionType == TransactionType.SC_MINT)
                    {
                        SCLogUtility.Log($"SC TX Detected (Mint): {tx.Hash}", "BlockTransactionValidatorService.ProcessIncomingTransactions()");
                        var scDataArray = JsonConvert.DeserializeObject<JArray>(tx.Data);
                        var scData = scDataArray[0];

                        if (scData != null)
                        {
                            var function = (string?)scData["Function"];
                            if (!string.IsNullOrWhiteSpace(function))
                            {
                                if (function == "Mint()")
                                {
                                    var scUID = (string?)scData["ContractUID"];
                                    if (!string.IsNullOrWhiteSpace(scUID))
                                    {
                                        SmartContractMain.SmartContractData.SetSmartContractIsPublished(scUID, blockHeight);//flags local SC to isPublished now
                                        SCLogUtility.Log($"SC Mint Completed: {scUID}", "BlockTransactionValidatorService.ProcessIncomingTransactions()");
                                    }
                                }
                            }
                        }
                    }

                    if (tx.TransactionType == TransactionType.NFT_TX || 
                        tx.TransactionType == TransactionType.FTKN_TX ||
                        tx.TransactionType == TransactionType.TKNZ_TX ||
                        tx.TransactionType == TransactionType.SC_TX)
                        await WalletContractWork.RunAsync(tx, tx.ToAddress, async () =>
                    {
                        SCLogUtility.Log($"SC TX Detected (TX): {tx.Hash}", "BlockTransactionValidatorService.ProcessIncomingTransactions()");
                        string function = "";
                        string data = "";
                        bool skip = false;
                        JToken? scData = null;
                        try
                        {
                            var scDataArray = JsonConvert.DeserializeObject<JArray>(tx.Data);
                            scData = scDataArray[0];
                            function = (string?)scData["Function"];
                            data = (string?)scData["Data"];

                            skip = true;
                        }
                        catch { }

                        try
                        {
                            if (!skip)
                            {
                                var jobj = JObject.Parse(tx.Data);
                                function = jobj["Function"]?.ToObject<string?>();
                            }
                        }
                        catch { }
                        if (!string.IsNullOrWhiteSpace(function))
                        {
                            switch (function)
                            {
                                case "Transfer()":
                                    if (!string.IsNullOrWhiteSpace(data))
                                    {
                                        var localFromAddress = AccountData.GetSingleAccount(tx.FromAddress);

                                        var locators = (string?)scData["Locators"];
                                        var md5List = (string?)scData["MD5List"];
                                        var scUID = (string?)scData["ContractUID"];

                                        SCLogUtility.Log($"SC Transfer: {scUID}", "BlockTransactionValidatorService.ProcessIncomingTransactions()");

                                        var sc = SmartContractMain.SmartContractData.GetSmartContract(scUID);

                                        // vBTC V2 default-asset mode: never queue beacon downloads for these tokens.
                                        if (Globals.VBTCDefaultAssetOnly && sc?.Features?.Exists(x => x.FeatureName == FeatureName.TokenizationV2) == true)
                                            locators = "NA";

                                        if (sc != null)
                                        {
                                            SCLogUtility.Log($"SC Transfer - SC has been generated.", "BlockTransactionValidatorService.ProcessIncomingTransactions()");
                                            if (localFromAddress == null)
                                            {
                                                if (locators != "NA")
                                                {
                                                    var assetList = await MD5Utility.GetAssetList(md5List);
                                                    var aqResult = AssetQueue.CreateAssetQueueItem(scUID, account.Address, locators, md5List, assetList, AssetQueue.TransferType.Download, true);
                                                    SCLogUtility.Log($"SC Transfer - Asset Queue items created.", "BlockTransactionValidatorService.ProcessIncomingTransactions()");
                                                    //await NFTAssetFileUtility.DownloadAssetFromBeacon(scUID, locators, md5List);
                                                }
                                                else
                                                {
                                                    SCLogUtility.Log($"SC Transfer - No Locators in TX.", "BlockTransactionValidatorService.ProcessIncomingTransactions()");
                                                }
                                            }
                                        }
                                        else
                                        {
                                            var transferTask = Task.Run(() => { SmartContractMain.SmartContractData.CreateSmartContract(data, chainUid: scUID); });
                                            bool isCompletedSuccessfully = transferTask.Wait(TimeSpan.FromMilliseconds(Globals.NFTTimeout * 1000));
                                            //testing
                                            //bool isCompletedSuccessfully = true;
                                            //transferTask.Wait();
                                            if (!isCompletedSuccessfully)
                                            {
                                                SCLogUtility.Log("Failed to decompile smart contract for transfer in time.", "BlockValidatorService.ValidateBlock()");
                                            }
                                            else
                                            {

                                                sc = SmartContractMain.SmartContractData.GetSmartContract(scUID);
                                                if(sc?.Features != null)
                                                {
                                                    if(sc.Features.Exists(x => x.FeatureName == FeatureName.Tokenization) && TokenizedBitcoin.RecordsReceivedContracts)
                                                    {
                                                        await TokenizedBitcoin.SaveSmartContract(sc, null, tx.ToAddress);
                                                    }
                                                }
                                                // vBTC V2 default-asset mode: never queue beacon downloads for these tokens.
                                                if (Globals.VBTCDefaultAssetOnly && sc?.Features?.Exists(x => x.FeatureName == FeatureName.TokenizationV2) == true)
                                                    locators = "NA";
                                                //download files here.
                                                if (localFromAddress == null)
                                                {
                                                    if (locators != "NA")
                                                    {
                                                        var assetList = await MD5Utility.GetAssetList(md5List);
                                                        var aqResult = AssetQueue.CreateAssetQueueItem(scUID, account.Address, locators, md5List, assetList, AssetQueue.TransferType.Download, true);
                                                        //await NFTAssetFileUtility.DownloadAssetFromBeacon(scUID, locators, md5List);
                                                    }

                                                }
                                            }
                                        }

                                        // Asked of the chain, not of the copy: a copy made from the transfer's code does not read the vault's feature.
                                        if (VerifiedXCore.Bitcoin.Services.VBTCService.ChainVaultForRecord(scUID) is { } chainVault)
                                        {
                                            // Ensure the local vBTC V2 record exists for the recipient (insert-only;
                                            // existing rows get owner-synced by StateData.TransferSmartContract).
                                            // Reserve-origin transfers are NOT final for 24h (NextOwner/IsLocked) —
                                            // stamp the current state-trei owner (the reserve), not the recipient;
                                            // the finalize sync flips it at unlock and callback leaves it correct.
                                            // Without this, a called-back transfer left the recipient's record
                                            // claiming ownership (and with it the whole BTC deposit balance).
                                            // The state's owner for any other transfer too: this runs behind the block, and a
                                            // later one may have moved the contract on.
                                            var vbtcLocalOwner = SmartContractStateTrei.GetSmartContractState(scUID)?.OwnerAddress
                                                ?? (tx.FromAddress.StartsWith("xRBX") ? tx.FromAddress : tx.ToAddress);
                                            // Filled from the vault as the chain has it, not from this wallet's copy: a copy can be of
                                            // another contract whose code gave this id.
                                            await VBTCContractV2.SaveSmartContract(chainVault, null, vbtcLocalOwner);
                                            // vBTC V2 default-asset mode: associate the local default logo; no beacon download needed.
                                            if (Globals.VBTCDefaultAssetOnly)
                                                await NFTAssetFileUtility.AssociateDefaultVBTCLogo(scUID);
                                        }

                                    }
                                    break;
                                case "Evolve()":
                                    if (!string.IsNullOrWhiteSpace(data))
                                    {
                                        SCLogUtility.Log($"NFT Evolve: {tx.Hash}", "BlockTransactionValidatorService.ProcessIncomingTransactions()");
                                        var evolveTask = Task.Run(() => { EvolvingFeature.EvolveNFT(tx); });
                                        bool isCompletedSuccessfully = evolveTask.Wait(TimeSpan.FromMilliseconds(Globals.NFTTimeout * 1000));
                                        if (!isCompletedSuccessfully)
                                        {
                                            SCLogUtility.Log("Failed to decompile smart contract for evolve in time.", "BlockValidatorService.ValidateBlock() - line 224");
                                        }
                                    }
                                    break;
                                case "Devolve()":
                                    if (!string.IsNullOrWhiteSpace(data))
                                    {
                                        SCLogUtility.Log($"NFT Devolve: {tx.Hash}", "BlockTransactionValidatorService.ProcessIncomingTransactions()");
                                        var devolveTask = Task.Run(() => { EvolvingFeature.DevolveNFT(tx); });
                                        bool isCompletedSuccessfully = devolveTask.Wait(TimeSpan.FromMilliseconds(Globals.NFTTimeout * 1000));
                                        if (!isCompletedSuccessfully)
                                        {
                                            SCLogUtility.Log("Failed to decompile smart contract for devolve in time.", "BlockValidatorService.ValidateBlock() - line 235");
                                        }
                                    }
                                    break;
                                case "ChangeEvolveStateSpecific()":
                                    if (!string.IsNullOrWhiteSpace(data))
                                    {
                                        SCLogUtility.Log($"NFT ChangeEvolveStateSpecific: {tx.Hash}", "BlockTransactionValidatorService.ProcessIncomingTransactions()");
                                        var evoSpecificTask = Task.Run(() => { EvolvingFeature.EvolveToSpecificStateNFT(tx); });
                                        bool isCompletedSuccessfully = evoSpecificTask.Wait(TimeSpan.FromMilliseconds(Globals.NFTTimeout * 1000));
                                        if (!isCompletedSuccessfully)
                                        {
                                            SCLogUtility.Log("Failed to decompile smart contract for evo/devo specific in time.", "BlockValidatorService.ValidateBlock() - line 246");
                                        }
                                    }
                                    break;
                                case "TokenContractOwnerChange()":
                                    {
                                        var jobj = JObject.Parse(tx.Data);
          
                                        var localFromAddress = AccountData.GetSingleAccount(tx.FromAddress);
                                        var scUID = jobj["ContractUID"]?.ToObject<string?>();


                                        SCLogUtility.Log($"NFT Transfer: {scUID}", "BlockTransactionValidatorService.ProcessIncomingTransactions()");

                                        var sc = SmartContractMain.SmartContractData.GetSmartContract(scUID);
                                        if (sc != null)
                                        {
                                            
                                        }
                                        else
                                        {
                                            var scState = SmartContractStateTrei.GetSmartContractState(scUID);
                                            if(scState != null)
                                            {
                                                var trill = scState.ContractData;
                                                var transferTask = Task.Run(() => { SmartContractMain.SmartContractData.CreateSmartContract(trill, chainUid: scUID); });
                                                bool isCompletedSuccessfully = transferTask.Wait(TimeSpan.FromMilliseconds(Globals.NFTTimeout * 1000));
                                                //testing
                                                //bool isCompletedSuccessfully = true;
                                                //transferTask.Wait();
                                                if (!isCompletedSuccessfully)
                                                {
                                                    SCLogUtility.Log("Failed to decompile smart contract for transfer in time.", "BlockValidatorService.ValidateBlock()");
                                                }
                                                else
                                                {
                                                    //download files here.

                                                }

                                            }
                                        }
                                        break;
                                    }
                                case "TransferCoin()":
                                    {
                                        string scUID = "";
                                        try
                                        {
                                            var scDataArray = JsonConvert.DeserializeObject<JArray>(tx.Data);
                                            scData = scDataArray[0];
                                            scUID = (string?)scData["ContractUID"];
                                            skip = true;
                                        }
                                        catch { }

                                        try
                                        {
                                            if (!skip)
                                            {
                                                var jobjTC = JObject.Parse(tx.Data);
                                                scUID = jobjTC["ContractUID"]?.ToObject<string?>();
                                            }
                                        }
                                        catch { }

                                        var scState = SmartContractStateTrei.GetSmartContractState(scUID);

                                        if (scState != null)
                                        {
                                            var transferTask = Task.Run(() => { SmartContractMain.SmartContractData.CreateSmartContract(scState.ContractData, chainUid: scUID); });
                                            bool isCompletedSuccessfully = transferTask.Wait(TimeSpan.FromMilliseconds(Globals.NFTTimeout * 1000));
                                            //testing
                                            //bool isCompletedSuccessfully = true;
                                            //transferTask.Wait();
                                            if (!isCompletedSuccessfully)
                                            {
                                                SCLogUtility.Log("Failed to decompile smart contract for transfer in time.", "BlockValidatorService.ValidateBlock()");
                                            }
                                            else
                                            {
                                                var sc = SmartContractMain.SmartContractData.GetSmartContract(scUID);
                                                if (sc?.Features != null)
                                                {
                                                    if (sc.Features.Exists(x => x.FeatureName == FeatureName.Tokenization))
                                                    {
                                                        await TokenizedBitcoin.SaveSmartContractCoinTransfer(sc, tx.ToAddress);

                                                        await Bitcoin.Bitcoin.TransferCoinAudit(scUID);

                                                        var postAuditTknz = await TokenizedBitcoin.GetTokenizedBitcoin(scUID);

                                                        if(VerifiedXCore.Bitcoin.Attestation.VaultLedgerStore.HasRows(scState))
                                                        {
                                                            var balanceList = VerifiedXCore.Bitcoin.Attestation.VaultLedgerStore.Rows(scState).ToList();
                                                            if(balanceList.Any())
                                                            {
                                                                var stateBalance = balanceList.Sum(x => x.Amount);
                                                                var totalBalance = postAuditTknz.Balance;
                                                                if(stateBalance > totalBalance)
                                                                {
                                                                    var txdata = TransactionData.GetAll();
                                                                    tx.TransactionStatus = TransactionStatus.Invalid;
                                                                    txdata.UpdateSafe(tx);

                                                                    //Delete because its invalid.
                                                                    TokenizedBitcoin.DeleteSmartContract(scUID);
                                                                }
                                                            }
                                                        }
                                                    }
                                                }
                                            }
                                        }

                                        
                                        break;
                                    }
                                case "TransferCoinMulti()":
                                    {
                                        var jobj = JObject.Parse(tx.Data);
                                        var signatureInput = jobj["SignatureInput"]?.ToObject<string?>();
                                        var amount = jobj["Amount"]?.ToObject<decimal?>();
                                        var inputs = jobj["Inputs"]?.ToObject<List<VBTCTransferInput>?>();

                                        if (inputs == null)
                                            return;

                                        if(inputs.Any())
                                        {
                                            foreach(var input in inputs)
                                            {
                                                var scState = SmartContractStateTrei.GetSmartContractState(input.SCUID);

                                                if(scState != null)
                                                {
                                                    var transferTask = Task.Run(() => { SmartContractMain.SmartContractData.CreateSmartContract(scState.ContractData, chainUid: input.SCUID); });
                                                    bool isCompletedSuccessfully = transferTask.Wait(TimeSpan.FromMilliseconds(Globals.NFTTimeout * 1000));
                                                    //testing
                                                    //bool isCompletedSuccessfully = true;
                                                    //transferTask.Wait();
                                                    if (!isCompletedSuccessfully)
                                                    {
                                                        SCLogUtility.Log("Failed to decompile smart contract for transfer in time.", "BlockValidatorService.ValidateBlock()");
                                                    }
                                                    else
                                                    {
                                                        var sc = SmartContractMain.SmartContractData.GetSmartContract(input.SCUID);
                                                        if (sc?.Features != null)
                                                        {
                                                            if (sc.Features.Exists(x => x.FeatureName == FeatureName.Tokenization))
                                                            {
                                                                await TokenizedBitcoin.SaveSmartContractCoinTransfer(sc, tx.ToAddress);

                                                                await Bitcoin.Bitcoin.TransferCoinAudit(input.SCUID);

                                                                var postAuditTknz = await TokenizedBitcoin.GetTokenizedBitcoin(input.SCUID);

                                                                if (VerifiedXCore.Bitcoin.Attestation.VaultLedgerStore.HasRows(scState))
                                                                {
                                                                    var balanceList = VerifiedXCore.Bitcoin.Attestation.VaultLedgerStore.Rows(scState).ToList();
                                                                    if (balanceList.Any())
                                                                    {
                                                                        var stateBalance = balanceList.Sum(x => x.Amount);
                                                                        var totalBalance = postAuditTknz.Balance;
                                                                        if (stateBalance > totalBalance)
                                                                        {
                                                                            var txdata = TransactionData.GetAll();
                                                                            tx.TransactionStatus = TransactionStatus.Invalid;
                                                                            txdata.UpdateSafe(tx);

                                                                            //Delete because its invalid.
                                                                            TokenizedBitcoin.DeleteSmartContract(input.SCUID);
                                                                        }
                                                                    }
                                                                }
                                                            }
                                                        }
                                                    }
                                                }
                                            }
                                        }

                                    }
                                    break;

                                default:
                                    break;
                            }
                        }
                    });
                }

                if(tx.TransactionType == TransactionType.TKNZ_WD_ARB)
                {
                    var txdata = TransactionData.GetAll();
                    tx.TransactionStatus = TransactionStatus.Success;
                    txdata.InsertSafe(tx);
                }

                // vBTC V2 Transaction Processing
                if (tx.TransactionType == TransactionType.VBTC_V2_TRANSFER)
                {
                    try
                    {
                        // Parse transaction data
                        var jobj = JObject.Parse(tx.Data);

                        // Multi-contract transfer variant (Function "TransferVBTCMultiV2()",
                        // committed post-gate only): same processing as the single shape, applied
                        // per input contract. Never reserve-deferred — the validator rejects xRBX
                        // multi senders.
                        if (jobj["Function"]?.ToObject<string?>() == Bitcoin.Services.VBTCService.MultiTransferFunction)
                        {
                            var multiInputs = jobj["Inputs"]?.ToObject<List<VBTCV2MultiTransferInput>?>();
                            if (multiInputs == null || !multiInputs.Any())
                            {
                                SCLogUtility.Log($"VBTC_V2_TRANSFER (multi) validation failed: Missing inputs",
                                    "BlockTransactionValidatorService.ProcessIncomingTransactions()");
                                var txdataMultiInvalid = TransactionData.GetAll();
                                tx.TransactionStatus = TransactionStatus.Invalid;
                                txdataMultiInvalid.InsertSafe(tx);
                                return;
                            }

                            // Validate every input contract exists via state trei (available on ALL nodes)
                            foreach (var input in multiInputs)
                            {
                                if (string.IsNullOrEmpty(input.SCUID) || SmartContractStateTrei.GetSmartContractState(input.SCUID) == null)
                                {
                                    SCLogUtility.Log($"VBTC_V2_TRANSFER (multi) validation failed: Contract not found in state trei - {input.SCUID}",
                                        "BlockTransactionValidatorService.ProcessIncomingTransactions()");
                                    var txdataMultiInvalid = TransactionData.GetAll();
                                    tx.TransactionStatus = TransactionStatus.Invalid;
                                    txdataMultiInvalid.InsertSafe(tx);
                                    return;
                                }
                            }

                            var txdataMultiSuccess = TransactionData.GetAll();
                            tx.TransactionStatus = TransactionStatus.Success;
                            txdataMultiSuccess.InsertSafe(tx);

                            // Per input: ensure local contract records exist (the recipient's
                            // wallet must see EVERY contract it received value on — balances live
                            // in the state trei, but wallet endpoints enumerate the local
                            // VBTCContractV2 table), then prune any contract this wallet no
                            // longer holds a claim on (startup-pass conditions, applied live).
                            foreach (var input in multiInputs)
                                await WalletContractWork.RunAsync(tx, tx.ToAddress, async () =>
                            {
                                try
                                {
                                    var scStateMulti = SmartContractStateTrei.GetSmartContractState(input.SCUID);
                                    var scMainRecMulti = AccountData.ReadForRestore(scStateMulti.SmartContractUID, scStateMulti.ContractData);
                                    if (scMainRecMulti?.Features?.Exists(x => x.FeatureName == FeatureName.TokenizationV2) == true
                                        && VerifiedXCore.Bitcoin.Services.VBTCService.WalletMayCreateVaultRecord(input.SCUID, scStateMulti.ContractData))
                                    {
                                        SmartContractMain.SmartContractData.SaveReadCopy(scMainRecMulti, input.SCUID, scStateMulti.ContractData);
                                        await VBTCContractV2.SaveSmartContractTransfer(scMainRecMulti, tx.ToAddress);
                                        if (Globals.VBTCDefaultAssetOnly)
                                            await NFTAssetFileUtility.AssociateDefaultVBTCLogo(input.SCUID);
                                    }
                                }
                                catch (Exception recEx)
                                {
                                    ErrorLogUtility.LogError($"VBTC-TRACE [3-LocalRecord]: FAILED to save local vBTC V2 contract records on multi receive. SCUID: {input.SCUID}. Error: {recEx.Message}",
                                        "BlockTransactionValidatorService.ProcessIncomingTransactions()");
                                }

                                try { VBTCContractV2.PruneLocalRecordsIfNoClaim(input.SCUID); } catch { }
                            });

                            SCLogUtility.Log($"VBTC_V2_TRANSFER (multi) validated successfully. From: {tx.FromAddress}, To: {tx.ToAddress}, Inputs: {multiInputs.Count}",
                                "BlockTransactionValidatorService.ProcessIncomingTransactions()");
                            return;
                        }

                        var scUID = jobj["ContractUID"]?.ToObject<string?>();
                        var fromAddress = jobj["FromAddress"]?.ToObject<string?>();
                        var toAddress = jobj["ToAddress"]?.ToObject<string?>();
                        var amount = jobj["Amount"]?.ToObject<decimal?>();

                        SCLogUtility.Log($"VBTC-TRACE [2-Handler]: processing TX {tx.Hash}. SCUID: {scUID}, {fromAddress} -> {toAddress}, Amount: {amount}",
                            "BlockTransactionValidatorService.ProcessIncomingTransactions()");

                        if (string.IsNullOrEmpty(scUID) || string.IsNullOrEmpty(fromAddress) ||
                            string.IsNullOrEmpty(toAddress) || !amount.HasValue)
                        {
                            SCLogUtility.Log($"VBTC_V2_TRANSFER validation failed: Missing required fields", 
                                "BlockTransactionValidatorService.ProcessIncomingTransactions()");
                            var txdata = TransactionData.GetAll();
                            tx.TransactionStatus = TransactionStatus.Invalid;
                            txdata.InsertSafe(tx);
                            return;
                        }

                        // Validate contract exists via state trei (available on ALL nodes)
                        var scStateTrei = SmartContractStateTrei.GetSmartContractState(scUID);
                        if (scStateTrei == null)
                        {
                            SCLogUtility.Log($"VBTC_V2_TRANSFER validation failed: Contract not found in state trei - {scUID}", 
                                "BlockTransactionValidatorService.ProcessIncomingTransactions()");
                            var txdata = TransactionData.GetAll();
                            tx.TransactionStatus = TransactionStatus.Invalid;
                            txdata.InsertSafe(tx);
                            return;
                        }

                        // NOTE: No sender-balance re-validation here. This TX is in a COMMITTED block —
                        // consensus (TransactionValidatorService.VerifyTX) already validated it, and by the
                        // time this wallet-side processor runs, StateData.TransferVBTCV2 has ALREADY applied
                        // the debit to the ledger, so any re-check double-counts the in-flight amount and
                        // ignores the owner's deposit balance (this previously produced false "Insufficient
                        // balance" rejections that blocked the recipient's wallet records). Informational only:
                        var scState = SmartContractStateTrei.GetSmartContractState(scUID);
                        if (VerifiedXCore.Bitcoin.Attestation.VaultLedgerStore.HasRows(scState))
                        {
                            var senderLedger = VerifiedXCore.Bitcoin.Attestation.VaultLedgerStore.Balance(scState, fromAddress);
                            SCLogUtility.Log($"VBTC-TRACE [2-Handler]: sender post-transfer ledger sum: {senderLedger} (informational — TX already committed)",
                                "BlockTransactionValidatorService.ProcessIncomingTransactions()");
                        }

                        // Mark as success and insert. Reserve-origin transfers are deferred until
                        // unlock, so show Reserved — UpdateTreiFromReserve flips it to Success at
                        // finalize (or CalledBack/Recovered).
                        var txdataSuccess = TransactionData.GetAll();
                        tx.TransactionStatus = tx.FromAddress.StartsWith("xRBX") ? TransactionStatus.Reserved : TransactionStatus.Success;
                        txdataSuccess.InsertSafe(tx);

                        // Ensure local contract records exist so the recipient's wallet can see this
                        // contract (balances live in state trei, but the wallet endpoints enumerate
                        // the local VBTCContractV2 table). Mirrors AccountData.RestoreAccount.
                        await WalletContractWork.RunAsync(tx, tx.ToAddress, async () =>
                        {
                            try
                            {
                                var recordExistedBefore = VBTCContractV2.GetContract(scUID) != null;
                                var scMainRec = AccountData.ReadForRestore(scStateTrei.SmartContractUID, scStateTrei.ContractData);
                                var hasV2Feature = scMainRec?.Features?.Exists(x => x.FeatureName == FeatureName.TokenizationV2) == true
                                    && VerifiedXCore.Bitcoin.Services.VBTCService.WalletMayCreateVaultRecord(scUID, scStateTrei.ContractData);
                                var logoAssociated = false;
                                if (hasV2Feature)
                                {
                                    SmartContractMain.SmartContractData.SaveReadCopy(scMainRec, scUID, scStateTrei.ContractData);
                                    await VBTCContractV2.SaveSmartContractTransfer(scMainRec, tx.ToAddress);
                                    if (Globals.VBTCDefaultAssetOnly)
                                        logoAssociated = await NFTAssetFileUtility.AssociateDefaultVBTCLogo(scUID);
                                }
                                var recordExistsAfter = VBTCContractV2.GetContract(scUID) != null;
                                SCLogUtility.Log($"VBTC-TRACE [3-LocalRecord]: SCUID: {scUID}. Decompiled: {scMainRec != null}, HasV2Feature: {hasV2Feature}, RecordExistedBefore: {recordExistedBefore}, RecordExistsAfter: {recordExistsAfter}, LogoAssociated: {logoAssociated}",
                                    "BlockTransactionValidatorService.ProcessIncomingTransactions()");
                            }
                            catch (Exception recEx)
                            {
                                ErrorLogUtility.LogError($"VBTC-TRACE [3-LocalRecord]: FAILED to save local vBTC V2 contract records on receive. SCUID: {scUID}. Error: {recEx.Message}",
                                    "BlockTransactionValidatorService.ProcessIncomingTransactions()");
                            }

                            // If no local address retains a claim on this contract (e.g. a same-wallet
                            // sender fully spent out), drop the local records live instead of waiting
                            // for the startup prune pass.
                            try { VBTCContractV2.PruneLocalRecordsIfNoClaim(scUID); } catch { }
                        });

                        SCLogUtility.Log($"VBTC_V2_TRANSFER validated successfully. From: {fromAddress}, To: {toAddress}, Amount: {amount.Value}, SCUID: {scUID}",
                            "BlockTransactionValidatorService.ProcessIncomingTransactions()");
                    }
                    catch (Exception ex)
                    {
                        SCLogUtility.Log($"VBTC_V2_TRANSFER validation error: {ex.Message}", 
                            "BlockTransactionValidatorService.ProcessIncomingTransactions()");
                        var txdata = TransactionData.GetAll();
                        tx.TransactionStatus = TransactionStatus.Invalid;
                        txdata.InsertSafe(tx);
                    }
                }

                if (tx.TransactionType == TransactionType.VBTC_V2_WITHDRAWAL_REQUEST)
                {
                    try
                    {
                        // Parse transaction data
                        var jobj = JObject.Parse(tx.Data);

                        // Multi-contract withdrawal request variant (Function
                        // "VBTCWithdrawalRequestMultiV2()"): the same post-consensus wallet
                        // bookkeeping as the single shape, applied per input contract. Each input is
                        // paid out later by its own Bitcoin transaction and finalized by its own
                        // single-shape WITHDRAWAL_COMPLETE.
                        if (jobj["Function"]?.ToObject<string?>() == Bitcoin.Services.VBTCService.MultiWithdrawalFunction)
                        {
                            var multiRequester = tx.FromAddress;
                            var multiBtcAddress = jobj["BTCAddress"]?.ToObject<string?>();
                            var multiFeeRate = jobj["FeeRate"]?.ToObject<int?>();
                            var multiInputs = jobj["Inputs"]?.ToObject<List<VBTCV2MultiWithdrawalInput>?>();

                            if (string.IsNullOrEmpty(multiBtcAddress) || !multiFeeRate.HasValue ||
                                multiInputs == null || !multiInputs.Any())
                            {
                                SCLogUtility.Log($"VBTC_V2_WITHDRAWAL_REQUEST (multi) validation failed: Missing required fields",
                                    "BlockTransactionValidatorService.ProcessIncomingTransactions()");
                                var txdataMultiInvalid = TransactionData.GetAll();
                                tx.TransactionStatus = TransactionStatus.Invalid;
                                txdataMultiInvalid.InsertSafe(tx);
                                return;
                            }

                            foreach (var input in multiInputs)
                            {
                                if (string.IsNullOrEmpty(input.SCUID) || SmartContractStateTrei.GetSmartContractState(input.SCUID) == null)
                                {
                                    SCLogUtility.Log($"VBTC_V2_WITHDRAWAL_REQUEST (multi) validation failed: Contract not found in state trei - {input.SCUID}",
                                        "BlockTransactionValidatorService.ProcessIncomingTransactions()");
                                    var txdataMultiInvalid = TransactionData.GetAll();
                                    tx.TransactionStatus = TransactionStatus.Invalid;
                                    txdataMultiInvalid.InsertSafe(tx);
                                    return;
                                }

                                // Per-contract gates, measured against the block's own height so
                                // replay stays deterministic (NOT the chain tip). Retired at
                                // VbtcWithdrawalConcurrencyHeight, like the consensus rule they mirror.
                                var multiGatesActive = !Bitcoin.Services.VBTCService.WithdrawalConcurrencyActive(blockHeight);
                                if (multiGatesActive && VBTCWithdrawalRequest.HasActiveContractRequest(input.SCUID, blockHeight, includeLocalOnlyRows: false))
                                {
                                    SCLogUtility.Log($"VBTC_V2_WITHDRAWAL_REQUEST (multi) validation failed: contract {input.SCUID} already has an active withdrawal",
                                        "BlockTransactionValidatorService.ProcessIncomingTransactions()");
                                    var txdataMultiInvalid = TransactionData.GetAll();
                                    tx.TransactionStatus = TransactionStatus.Invalid;
                                    txdataMultiInvalid.InsertSafe(tx);
                                    return;
                                }

                                if (multiGatesActive && VBTCWithdrawalRequest.IsRequestorInRepeatCooldown(multiRequester, input.SCUID, blockHeight))
                                {
                                    SCLogUtility.Log($"VBTC_V2_WITHDRAWAL_REQUEST (multi) validation failed: requestor {multiRequester} in repeat-request cooldown for contract {input.SCUID}",
                                        "BlockTransactionValidatorService.ProcessIncomingTransactions()");
                                    var txdataMultiInvalid = TransactionData.GetAll();
                                    tx.TransactionStatus = TransactionStatus.Invalid;
                                    txdataMultiInvalid.InsertSafe(tx);
                                    return;
                                }

                                // No balance re-check: consensus validated the mined request, and this runs after the
                                // state apply (a re-check double-counts the debit) - and must never ask Electrum
                                // while syncing blocks.
                            }

                            var txdataMultiSuccess = TransactionData.GetAll();
                            tx.TransactionStatus = TransactionStatus.Success;
                            txdataMultiSuccess.InsertSafe(tx);

                            SCLogUtility.Log($"VBTC_V2_WITHDRAWAL_REQUEST (multi) validated successfully. Requester: {multiRequester}, Inputs: {multiInputs.Count}, Destination: {multiBtcAddress}",
                                "BlockTransactionValidatorService.ProcessIncomingTransactions()");
                            return;
                        }

                            var scUID = jobj["ContractUID"]?.ToObject<string?>();
                            var btcAddress = jobj["BTCAddress"]?.ToObject<string?>();
                            var amount = jobj["Amount"]?.ToObject<decimal?>();
                            var feeRate = jobj["FeeRate"]?.ToObject<int?>();

                            // FIND-002 FIX: Use tx.FromAddress as the requester, NOT tx.Data.OwnerAddress
                            var requesterAddress = tx.FromAddress;

                            if (string.IsNullOrEmpty(scUID) || string.IsNullOrEmpty(btcAddress) || 
                                !amount.HasValue || !feeRate.HasValue)
                            {
                                SCLogUtility.Log($"VBTC_V2_WITHDRAWAL_REQUEST validation failed: Missing required fields", 
                                    "BlockTransactionValidatorService.ProcessIncomingTransactions()");
                                var txdata = TransactionData.GetAll();
                                tx.TransactionStatus = TransactionStatus.Invalid;
                                txdata.InsertSafe(tx);
                                return;
                            }

                            // VX-01: mirror the consensus amount rule for local bookkeeping (a
                            // non-positive request is never applied by StateData).
                            var wdAmountError = Bitcoin.Services.VBTCService.GetVbtcAmountError(amount, "vBTC V2 withdrawal request");
                            if (wdAmountError != null)
                            {
                                SCLogUtility.Log($"VBTC_V2_WITHDRAWAL_REQUEST validation failed: {wdAmountError}",
                                    "BlockTransactionValidatorService.ProcessIncomingTransactions()");
                                var txdata = TransactionData.GetAll();
                                tx.TransactionStatus = TransactionStatus.Invalid;
                                txdata.InsertSafe(tx);
                                return;
                            }

                            // Validate contract exists via state trei (available on ALL nodes)
                            var scStateTrei = SmartContractStateTrei.GetSmartContractState(scUID);
                            if (scStateTrei == null)
                            {
                                SCLogUtility.Log($"VBTC_V2_WITHDRAWAL_REQUEST validation failed: Contract not found in state trei - {scUID}", 
                                    "BlockTransactionValidatorService.ProcessIncomingTransactions()");
                                var txdata = TransactionData.GetAll();
                                tx.TransactionStatus = TransactionStatus.Invalid;
                                txdata.InsertSafe(tx);
                                return;
                            }

                            // S3C §0: per-CONTRACT active-withdrawal gate (was per-user). Measure
                            // expiry against the block's own height so the rule stays deterministic
                            // under block replay/sync (NOT the chain tip).
                            // includeLocalOnlyRows: false — consensus must not read rows that exist on
                            // this node only (fork vector; activates at V2WithdrawalExpiryFixHeight).
                            // Retired at VbtcWithdrawalConcurrencyHeight, with the cooldown below.
                            var singleGatesActive = !Bitcoin.Services.VBTCService.WithdrawalConcurrencyActive(blockHeight);
                            if (singleGatesActive && VBTCWithdrawalRequest.HasActiveContractRequest(scUID, blockHeight, includeLocalOnlyRows: false))
                            {
                                SCLogUtility.Log($"VBTC_V2_WITHDRAWAL_REQUEST validation failed: contract {scUID} already has an active withdrawal",
                                    "BlockTransactionValidatorService.ProcessIncomingTransactions()");
                                var txdata = TransactionData.GetAll();
                                tx.TransactionStatus = TransactionStatus.Invalid;
                                txdata.InsertSafe(tx);
                                return;
                            }

                            // Anti-griefing (V2WithdrawalExpiryFixHeight): repeat-request cooldown after an
                            // expired-incomplete request by the same requestor. Deterministic: mined
                            // RequestBlockHeight + the block's own height.
                            if (singleGatesActive && VBTCWithdrawalRequest.IsRequestorInRepeatCooldown(requesterAddress, scUID, blockHeight))
                            {
                                SCLogUtility.Log($"VBTC_V2_WITHDRAWAL_REQUEST validation failed: requestor {requesterAddress} in repeat-request cooldown for contract {scUID}",
                                    "BlockTransactionValidatorService.ProcessIncomingTransactions()");
                                var txdata = TransactionData.GetAll();
                                tx.TransactionStatus = TransactionStatus.Invalid;
                                txdata.InsertSafe(tx);
                                return;
                            }

                            // No balance re-check here: this is post-consensus wallet bookkeeping for a mined request
                            // (it runs after the state apply, so a re-check double-counts the debit), and it must never
                            // ask Electrum while syncing blocks - a failed lookup stamped valid requests Invalid.

                            // Mark as success and insert
                            var txdataSuccess = TransactionData.GetAll();
                            tx.TransactionStatus = TransactionStatus.Success;
                            txdataSuccess.InsertSafe(tx);

                            SCLogUtility.Log($"VBTC_V2_WITHDRAWAL_REQUEST validated successfully. Requester: {requesterAddress}, Amount: {amount.Value} BTC, Destination: {btcAddress}, SCUID: {scUID}", 
                                "BlockTransactionValidatorService.ProcessIncomingTransactions()");
                    }
                    catch (Exception ex)
                    {
                        SCLogUtility.Log($"VBTC_V2_WITHDRAWAL_REQUEST validation error: {ex.Message}", 
                            "BlockTransactionValidatorService.ProcessIncomingTransactions()");
                        var txdata = TransactionData.GetAll();
                        tx.TransactionStatus = TransactionStatus.Invalid;
                        txdata.InsertSafe(tx);
                    }
                }

                if (tx.TransactionType == TransactionType.VBTC_V2_WITHDRAWAL_COMPLETE)
                {
                    try
                    {
                        // Parse transaction data
                        var jobj = JObject.Parse(tx.Data);
                        var scUID = jobj["ContractUID"]?.ToObject<string?>();
                        var withdrawalRequestHash = jobj["WithdrawalRequestHash"]?.ToObject<string?>();
                        var btcTxHash = jobj["BTCTransactionHash"]?.ToObject<string?>();

                        if (string.IsNullOrEmpty(scUID) || string.IsNullOrEmpty(withdrawalRequestHash) || 
                            string.IsNullOrEmpty(btcTxHash))
                        {
                            SCLogUtility.Log($"VBTC_V2_WITHDRAWAL_COMPLETE validation failed: Missing required fields", 
                                "BlockTransactionValidatorService.ProcessIncomingTransactions()");
                            var txdata = TransactionData.GetAll();
                            tx.TransactionStatus = TransactionStatus.Invalid;
                            txdata.InsertSafe(tx);
                            return;
                        }

                        // Validate contract exists via state trei (available on ALL nodes)
                        var scStateComplete = SmartContractStateTrei.GetSmartContractState(scUID);
                        if (scStateComplete == null)
                        {
                            SCLogUtility.Log($"VBTC_V2_WITHDRAWAL_COMPLETE validation failed: Contract not found in state trei - {scUID}", 
                                "BlockTransactionValidatorService.ProcessIncomingTransactions()");
                            var txdata = TransactionData.GetAll();
                            tx.TransactionStatus = TransactionStatus.Invalid;
                            txdata.InsertSafe(tx);
                            return;
                        }

                        // FIND-002 FIX: Look up the withdrawal request by transaction hash and validate requester.
                        // NOTE: VBTCWithdrawalRequest is a LOCAL DB record — only the wallet node that created
                        // the withdrawal request has it. Remote nodes processing this block won't have it.
                        // When not found, fall back to lightweight validation (contract + BTC hash checked below).
                        // Contract-scoped: a multi-contract request mints one row per contract
                        // under this hash, and this COMPLETE finalizes its own contract's row.
                        var withdrawalRequest = VBTCWithdrawalRequest.GetByTransactionHash(withdrawalRequestHash, scUID);
                        if (withdrawalRequest != null)
                        {
                            // Full validation path (local node has the request record)
                            // FIND-002 + FIND-028 FIX: Allow the original requester OR an active vBTC validator
                            if (withdrawalRequest.RequestorAddress != tx.FromAddress)
                            {
                                var completingValidator = Bitcoin.Services.VBTCValidatorRegistry.GetValidator(tx.FromAddress);
                                if (completingValidator == null || !completingValidator.IsActive)
                                {
                                    SCLogUtility.Log($"VBTC_V2_WITHDRAWAL_COMPLETE validation failed: tx.FromAddress ({tx.FromAddress}) is neither the original requester ({withdrawalRequest.RequestorAddress}) nor an active vBTC validator",
                                        "BlockTransactionValidatorService.ProcessIncomingTransactions()");
                                    var txdata = TransactionData.GetAll();
                                    tx.TransactionStatus = TransactionStatus.Invalid;
                                    txdata.InsertSafe(tx);
                                    return;
                                }
                                SCLogUtility.Log($"VBTC_V2_WITHDRAWAL_COMPLETE: Validator {tx.FromAddress} completing withdrawal on behalf of requester {withdrawalRequest.RequestorAddress}",
                                    "BlockTransactionValidatorService.ProcessIncomingTransactions()");
                            }

                            if (withdrawalRequest.IsCompleted)
                            {
                                SCLogUtility.Log($"VBTC_V2_WITHDRAWAL_COMPLETE validation failed: Withdrawal request already completed - {withdrawalRequestHash}",
                                    "BlockTransactionValidatorService.ProcessIncomingTransactions()");
                                var txdata = TransactionData.GetAll();
                                tx.TransactionStatus = TransactionStatus.Invalid;
                                txdata.InsertSafe(tx);
                                return;
                            }
                        }
                        else
                        {
                            // Lightweight validation path (remote node — no local withdrawal request record).
                            // Contract existence already validated above. Log and allow through.
                            SCLogUtility.Log($"[VBTC V2] Withdrawal request not in local DB for hash: {withdrawalRequestHash}. " +
                                $"Allowing block TX through with lightweight validation (contract exists in State Trei).",
                                "BlockTransactionValidatorService.ProcessIncomingTransactions()");
                        }

                        // Validate Bitcoin transaction hash format (basic check - should be 64 hex chars)
                        if (btcTxHash.Length != 64 || !System.Text.RegularExpressions.Regex.IsMatch(btcTxHash, "^[0-9a-fA-F]{64}$"))
                        {
                            SCLogUtility.Log($"VBTC_V2_WITHDRAWAL_COMPLETE validation failed: Invalid Bitcoin transaction hash format - {btcTxHash}", 
                                "BlockTransactionValidatorService.ProcessIncomingTransactions()");
                            var txdata = TransactionData.GetAll();
                            tx.TransactionStatus = TransactionStatus.Invalid;
                            txdata.InsertSafe(tx);
                            return;
                        }

                        // Mark as success and insert
                        var txdataSuccess = TransactionData.GetAll();
                        tx.TransactionStatus = TransactionStatus.Success;
                        txdataSuccess.InsertSafe(tx);

                        SCLogUtility.Log($"VBTC_V2_WITHDRAWAL_COMPLETE validated successfully. Requester: {withdrawalRequest?.RequestorAddress ?? tx.FromAddress}, SCUID: {scUID}, BTCTxHash: {btcTxHash}, RequestHash: {withdrawalRequestHash}", 
                            "BlockTransactionValidatorService.ProcessIncomingTransactions()");
                    }
                    catch (Exception ex)
                    {
                        SCLogUtility.Log($"VBTC_V2_WITHDRAWAL_COMPLETE validation error: {ex.Message}",
                            "BlockTransactionValidatorService.ProcessIncomingTransactions()");
                        var txdata = TransactionData.GetAll();
                        tx.TransactionStatus = TransactionStatus.Invalid;
                        txdata.InsertSafe(tx);
                    }
                }

                // FIND-018 Fix: vBTC V2 Withdrawal Cancellation - Block-level validation
                // VbtcCancellationVoteRulesHeight: this runs AFTER the block's state was applied, so re-checking the
                // rules here judges the transaction against its own effect (the vote that decided a cancellation would
                // read "already decided" and be stamped Invalid). Post-gate the wallet record follows what was applied.
                var cancelVoteByRules = Bitcoin.Services.VBTCCancellationVoting.RulesActive(blockHeight);
                // A vault the chain watches holds no cancellation vote: its cancel took effect when it was applied and
                // opens no cancellation record, so the test below would stamp an applied cancel Invalid.
                var cancelOnWatchedVault = tx.TransactionType == TransactionType.VBTC_V2_WITHDRAWAL_CANCEL && Bitcoin.Attestation.BtcWithdrawals.IsWatched(tx);
                if (cancelOnWatchedVault)
                {
                    var txdataWatched = TransactionData.GetAll();
                    tx.TransactionStatus = TransactionStatus.Success;
                    txdataWatched.InsertSafe(tx);
                    SCLogUtility.Log($"VBTC_V2_WITHDRAWAL_CANCEL in block: {tx.Hash}, from {tx.FromAddress} (a vault the chain watches: applied at once, no vote).",
                        "BlockTransactionValidatorService.ProcessIncomingTransactions()");
                }
                if (cancelVoteByRules && !cancelOnWatchedVault && tx.TransactionType == TransactionType.VBTC_V2_WITHDRAWAL_CANCEL)
                {
                    var created = VBTCWithdrawalCancellation.GetCancellation($"{VBTCWithdrawalCancellation.OnChainUidPrefix}{tx.Hash}");
                    if (created == null)
                    {
                        SCLogUtility.Log($"VBTC_V2_WITHDRAWAL_CANCEL {tx.Hash} was mined but did not open a cancellation (see the node's error log for the reason).",
                            "BlockTransactionValidatorService.ProcessIncomingTransactions()");
                        var txdata = TransactionData.GetAll();
                        tx.TransactionStatus = TransactionStatus.Invalid;
                        txdata.InsertSafe(tx);
                    }
                    else
                    {
                        SCLogUtility.Log($"VBTC_V2_WITHDRAWAL_CANCEL applied. Requester: {tx.FromAddress}, SCUID: {created.SmartContractUID}, WithdrawalHash: {created.WithdrawalRequestHash}, CancellationUID: {created.CancellationUID}",
                            "BlockTransactionValidatorService.ProcessIncomingTransactions()");
                    }
                }

                if (cancelVoteByRules && tx.TransactionType == TransactionType.VBTC_V2_WITHDRAWAL_VOTE)
                {
                    string? votedUid = null;
                    try { votedUid = JObject.Parse(tx.Data)["CancellationUID"]?.ToObject<string?>(); } catch { }
                    var voted = string.IsNullOrEmpty(votedUid) ? null : VBTCWithdrawalCancellation.GetCancellation(votedUid);
                    if (!VBTCWithdrawalCancellation.WasVoteCounted(voted, tx.FromAddress, tx.Hash))
                    {
                        SCLogUtility.Log($"VBTC_V2_WITHDRAWAL_VOTE {tx.Hash} from {tx.FromAddress} was mined but not counted (see the node's error log for the reason).",
                            "BlockTransactionValidatorService.ProcessIncomingTransactions()");
                        var txdata = TransactionData.GetAll();
                        tx.TransactionStatus = TransactionStatus.Invalid;
                        txdata.InsertSafe(tx);
                    }
                    else
                    {
                        SCLogUtility.Log($"VBTC_V2_WITHDRAWAL_VOTE counted. Voter: {tx.FromAddress}, CancellationUID: {votedUid}",
                            "BlockTransactionValidatorService.ProcessIncomingTransactions()");
                    }
                }

                if (!cancelVoteByRules && tx.TransactionType == TransactionType.VBTC_V2_WITHDRAWAL_CANCEL)
                {
                    try
                    {
                        var jobj = JObject.Parse(tx.Data);
                        var scUID = jobj["ContractUID"]?.ToObject<string?>();
                        var withdrawalRequestHash = jobj["WithdrawalRequestHash"]?.ToObject<string?>();

                        if (string.IsNullOrEmpty(scUID) || string.IsNullOrEmpty(withdrawalRequestHash))
                        {
                            SCLogUtility.Log($"VBTC_V2_WITHDRAWAL_CANCEL validation failed: Missing required fields",
                                "BlockTransactionValidatorService.ProcessIncomingTransactions()");
                            var txdata = TransactionData.GetAll();
                            tx.TransactionStatus = TransactionStatus.Invalid;
                            txdata.InsertSafe(tx);
                        }
                        else
                        {
                            var withdrawalRequest = VBTCWithdrawalRequest.GetByTransactionHash(withdrawalRequestHash, scUID);
                            if (withdrawalRequest == null)
                            {
                                SCLogUtility.Log($"VBTC_V2_WITHDRAWAL_CANCEL validation failed: Withdrawal request not found - {withdrawalRequestHash}",
                                    "BlockTransactionValidatorService.ProcessIncomingTransactions()");
                                var txdata = TransactionData.GetAll();
                                tx.TransactionStatus = TransactionStatus.Invalid;
                                txdata.InsertSafe(tx);
                            }
                            else if (withdrawalRequest.RequestorAddress != tx.FromAddress)
                            {
                                SCLogUtility.Log($"VBTC_V2_WITHDRAWAL_CANCEL validation failed: tx.FromAddress ({tx.FromAddress}) does not match requestor ({withdrawalRequest.RequestorAddress})",
                                    "BlockTransactionValidatorService.ProcessIncomingTransactions()");
                                var txdata = TransactionData.GetAll();
                                tx.TransactionStatus = TransactionStatus.Invalid;
                                txdata.InsertSafe(tx);
                            }
                            else if (withdrawalRequest.IsCompleted)
                            {
                                SCLogUtility.Log($"VBTC_V2_WITHDRAWAL_CANCEL validation failed: Withdrawal already completed/cancelled - {withdrawalRequestHash}",
                                    "BlockTransactionValidatorService.ProcessIncomingTransactions()");
                                var txdata = TransactionData.GetAll();
                                tx.TransactionStatus = TransactionStatus.Invalid;
                                txdata.InsertSafe(tx);
                            }
                            else
                            {
                                SCLogUtility.Log($"VBTC_V2_WITHDRAWAL_CANCEL validated successfully. Requester: {tx.FromAddress}, SCUID: {scUID}, WithdrawalHash: {withdrawalRequestHash}",
                                    "BlockTransactionValidatorService.ProcessIncomingTransactions()");
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        SCLogUtility.Log($"VBTC_V2_WITHDRAWAL_CANCEL validation error: {ex.Message}",
                            "BlockTransactionValidatorService.ProcessIncomingTransactions()");
                        var txdata = TransactionData.GetAll();
                        tx.TransactionStatus = TransactionStatus.Invalid;
                        txdata.InsertSafe(tx);
                    }
                }

                // FIND-018 Fix: vBTC V2 Withdrawal Vote - Block-level validation
                if (!cancelVoteByRules && tx.TransactionType == TransactionType.VBTC_V2_WITHDRAWAL_VOTE)
                {
                    try
                    {
                        var jobj = JObject.Parse(tx.Data);
                        var cancellationUID = jobj["CancellationUID"]?.ToObject<string?>();

                        if (string.IsNullOrEmpty(cancellationUID))
                        {
                            SCLogUtility.Log($"VBTC_V2_WITHDRAWAL_VOTE validation failed: Missing CancellationUID",
                                "BlockTransactionValidatorService.ProcessIncomingTransactions()");
                            var txdata = TransactionData.GetAll();
                            tx.TransactionStatus = TransactionStatus.Invalid;
                            txdata.InsertSafe(tx);
                        }
                        else
                        {
                            var cancellation = VBTCWithdrawalCancellation.GetCancellation(cancellationUID);
                            if (cancellation == null)
                            {
                                SCLogUtility.Log($"VBTC_V2_WITHDRAWAL_VOTE validation failed: Cancellation not found - {cancellationUID}",
                                    "BlockTransactionValidatorService.ProcessIncomingTransactions()");
                                var txdata = TransactionData.GetAll();
                                tx.TransactionStatus = TransactionStatus.Invalid;
                                txdata.InsertSafe(tx);
                            }
                            else if (cancellation.IsProcessed)
                            {
                                SCLogUtility.Log($"VBTC_V2_WITHDRAWAL_VOTE validation failed: Cancellation already processed - {cancellationUID}",
                                    "BlockTransactionValidatorService.ProcessIncomingTransactions()");
                                var txdata = TransactionData.GetAll();
                                tx.TransactionStatus = TransactionStatus.Invalid;
                                txdata.InsertSafe(tx);
                            }
                            else
                            {
                                var validator = Bitcoin.Services.VBTCValidatorRegistry.GetValidator(tx.FromAddress);
                                if (validator == null || !validator.IsActive)
                                {
                                    SCLogUtility.Log($"VBTC_V2_WITHDRAWAL_VOTE validation failed: {tx.FromAddress} is not an active vBTC validator",
                                        "BlockTransactionValidatorService.ProcessIncomingTransactions()");
                                    var txdata = TransactionData.GetAll();
                                    tx.TransactionStatus = TransactionStatus.Invalid;
                                    txdata.InsertSafe(tx);
                                }
                                else
                                {
                                    SCLogUtility.Log($"VBTC_V2_WITHDRAWAL_VOTE validated successfully. Voter: {tx.FromAddress}, CancellationUID: {cancellationUID}",
                                        "BlockTransactionValidatorService.ProcessIncomingTransactions()");
                                }
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        SCLogUtility.Log($"VBTC_V2_WITHDRAWAL_VOTE validation error: {ex.Message}",
                            "BlockTransactionValidatorService.ProcessIncomingTransactions()");
                        var txdata = TransactionData.GetAll();
                        tx.TransactionStatus = TransactionStatus.Invalid;
                        txdata.InsertSafe(tx);
                    }
                }

                // A fee bump for a pinned withdrawal (watched vaults). Post-consensus wallet bookkeeping only: the rule
                // was applied in state; here the wallet's own copy of the transaction is marked mined.
                if (tx.TransactionType == TransactionType.VBTC_V2_COIN_PIN)
                {
                    var txdataBump = TransactionData.GetAll();
                    tx.TransactionStatus = TransactionStatus.Success;
                    txdataBump.InsertSafe(tx);
                    SCLogUtility.Log($"VBTC_V2_COIN_PIN (withdrawal fee bump or release) in block: {tx.Hash}, from {tx.FromAddress}",
                        "BlockTransactionValidatorService.ProcessIncomingTransactions()");
                }

                if (tx.TransactionType == TransactionType.VBTC_V2_BRIDGE_LOCK ||
                    tx.TransactionType == TransactionType.VBTC_V2_BRIDGE_UNLOCK ||
                    tx.TransactionType == TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK ||
                    tx.TransactionType == TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC ||
                    tx.TransactionType == TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC_COMPLETE ||
                    tx.TransactionType == TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC_FAIL ||
                    tx.TransactionType == TransactionType.VBTC_V2_BRIDGE_BURN_REFUND)
                {
                    try
                    {
                        // S3C §6.3: reject a bridge-lock for an S3C contract at block validation too
                        // (IsS3C read from state trei) — defense against a malicious-producer bypass.
                        if (tx.TransactionType == TransactionType.VBTC_V2_BRIDGE_LOCK)
                        {
                            var blScUID = JObject.Parse(tx.Data)["ContractUID"]?.ToObject<string>();
                            if (!string.IsNullOrEmpty(blScUID) && Bitcoin.Services.VBTCService.ResolveContractIsS3C(blScUID))
                            {
                                SCLogUtility.Log($"VBTC_V2_BRIDGE_LOCK rejected: S3C contract {blScUID} cannot bridge",
                                    "BlockTransactionValidatorService.ProcessIncomingTransactions()");
                                var txdataInv = TransactionData.GetAll();
                                tx.TransactionStatus = TransactionStatus.Invalid;
                                txdataInv.InsertSafe(tx);
                                return;
                            }
                        }

                        var txdataSuccess = TransactionData.GetAll();
                        tx.TransactionStatus = TransactionStatus.Success;
                        txdataSuccess.InsertSafe(tx);
                        SCLogUtility.Log($"VBTC_V2 bridge tx in block: {tx.Hash}, Type: {tx.TransactionType}",
                            "BlockTransactionValidatorService.ProcessIncomingTransactions()");
                    }
                    catch (Exception ex)
                    {
                        SCLogUtility.Log($"VBTC_V2 bridge tx error: {ex.Message}",
                            "BlockTransactionValidatorService.ProcessIncomingTransactions()");
                        var txdata = TransactionData.GetAll();
                        tx.TransactionStatus = TransactionStatus.Invalid;
                        txdata.InsertSafe(tx);
                    }
                }

                if (tx.TransactionType == TransactionType.ADNR)
                {
                    var scData = JObject.Parse(tx.Data);

                    if (scData != null)
                    {
                        var function = (string?)scData["Function"];
                        if (!string.IsNullOrWhiteSpace(function))
                        {
                            if (function == "AdnrTransfer()")
                            {
                                await Account.TransferAdnrToAccount(tx.FromAddress, tx.ToAddress);
                            }
                            if (function == "BTCAdnrTransfer()")
                            {
                                var BTCToAddress = (string?)scData["BTCToAddress"];
                                if (!string.IsNullOrWhiteSpace(BTCToAddress))
                                {
                                    await BitcoinAccount.TransferAdnrToAccount(BTCToAddress);
                                }
                            }
                        }
                    }
                }
            }
        }

        #endregion

        #region Process Outgoing (from) Transactions

        public static async Task ProcessOutgoingTransaction(Transaction tx, Account account, long blockHeight)
        {
            // Shallow-clone before negating: `tx` is the same instance still sitting in
            // block.Transactions, and the incoming pass re-iterates that list — mutating
            // it in place gave same-wallet recipients negative-amount/fee rows.
            var fromTx = new Transaction
            {
                Hash = tx.Hash,
                ToAddress = tx.ToAddress,
                FromAddress = tx.FromAddress,
                Amount = tx.Amount * -1M,
                Fee = tx.Fee * -1M,
                Nonce = tx.Nonce,
                Timestamp = tx.Timestamp,
                Data = tx.Data,
                UnlockTime = tx.UnlockTime,
                Signature = tx.Signature,
                Height = tx.Height,
                TransactionType = tx.TransactionType,
                TransactionRating = tx.TransactionRating,
                TransactionStatus = tx.TransactionStatus
            };

            TransactionData.UpdateTxStatusAndHeight(fromTx, TransactionStatus.Success, blockHeight);

            // vBTC V2 transfer (single or multi shape): the ledger debits were applied at
            // state-apply before this wallet pass runs, so if this send fully consumed the
            // wallet's balance on a contract it has no other claim to (not owner/NextOwner,
            // no other local holder, no pending inbound reserve credit), drop the local
            // records live — same conditions as the startup prune pass. xRBX senders never
            // route here (reserve sends defer their debit until unlock).
            if (tx.TransactionType == TransactionType.VBTC_V2_TRANSFER)
            {
                try
                {
                    foreach (var (scUidOut, _) in Bitcoin.Services.VBTCService.GetVbtcV2TransferOutflows(tx))
                        VBTCContractV2.PruneLocalRecordsIfNoClaim(scUidOut);
                }
                catch { }
            }

            if (tx.TransactionType != TransactionType.TX)
            {
                if (tx.TransactionType == TransactionType.NFT_TX || 
                    tx.TransactionType == TransactionType.FTKN_TX ||
                    tx.TransactionType == TransactionType.FTKN_MINT ||
                    tx.TransactionType == TransactionType.FTKN_BURN ||
                    tx.TransactionType == TransactionType.TKNZ_TX)
                    await WalletContractWork.RunAsync(tx, tx.FromAddress, async () =>
                {
                    string scUID = "";
                    string function = "";
                    bool skip = false;
                    bool isToken = false;
                    JToken? scData = null;
                    JArray? scDataArray = null;
                    try
                    {
                        scDataArray = JsonConvert.DeserializeObject<JArray>(tx.Data);
                        scData = scDataArray[0];
                        scUID = (string?)scData["ContractUID"];
                        function = (string?)scData["Function"];
                        skip = true;
                    }
                    catch { }

                    try
                    {
                        if (!skip)
                        {
                            var jobj = JObject.Parse(tx.Data);
                            function = jobj["Function"]?.ToObject<string?>();
                            scUID = jobj["ContractUID"]?.ToObject<string?>();
                            isToken = true;
                        }
                    }
                    catch { }

                    //do transfer logic here! This is for person giving away or feature actions
                    
                    

                    if (!string.IsNullOrWhiteSpace(function))
                    {
                        if(function == "TokenDeploy()")
                        {
                            if(scUID != null)
                            {
                                if (!Globals.Tokens.TryGetValue(scUID, out var token))
                                {
                                    var stateToken = SmartContractStateTrei.GetSmartContractState(scUID);
                                    if(stateToken != null)
                                    {
                                        var tokenDetails = stateToken.TokenDetails;
                                        if(tokenDetails != null)
                                        {
                                            Globals.Tokens.TryAdd(scUID, tokenDetails); 
                                        }
                                    }
                                }
                            }
                            
                        }
                        if (function == "TokenMint()")
                        {
                            if (scUID != null)
                            {
                                if (!Globals.Tokens.TryGetValue(scUID, out var token))
                                {
                                    var stateToken = SmartContractStateTrei.GetSmartContractState(scUID);
                                    if (stateToken != null)
                                    {
                                        var tokenDetails = stateToken.TokenDetails;
                                        if (tokenDetails != null)
                                        {
                                            Globals.Tokens.TryAdd(scUID, tokenDetails);
                                        }
                                    }
                                }
                            }
                        }

                        if(function == "TokenBurn()")
                        {
                            if (scUID != null)
                            {
                                if (!Globals.Tokens.TryGetValue(scUID, out var token))
                                {
                                    var stateToken = SmartContractStateTrei.GetSmartContractState(scUID);
                                    if (stateToken != null)
                                    {
                                        var tokenDetails = stateToken.TokenDetails;
                                        if (tokenDetails != null)
                                        {
                                            Globals.Tokens.TryAdd(scUID, tokenDetails);
                                        }
                                    }
                                }
                            }
                        }

                        if(function == "TokenVoteTopicCast()")
                        {
                            var jobj = JObject.Parse(tx.Data);
                            var topicUID = jobj["TopicUID"]?.ToObject<string?>();
                            var voteType = jobj["VoteType"]?.ToObject<VoteType?>();

                            //var vote = new TokenVote { 
                            //    Address = tx.FromAddress,
                            //    BlockHeight = blockHeight,
                            //    TopicUID = topicUID,
                            //    TransactionHash = tx.Hash,
                            //    VoteType = voteType.Value,
                            //    SmartContractUID = scUID
                            //};

                            //TokenVote.SaveVote(vote);
                        }

                        if (function == "Transfer()")
                        {
                            if (!string.IsNullOrWhiteSpace(scUID))
                            {
                                var scStateTreiRec = SmartContractStateTrei.GetSmartContractState(scUID);
                                var scs = SmartContractMain.SmartContractData.GetSmartContract(scUID);

                                if (scs != null)
                                {
                                    if (scs.Features != null)
                                    {
                                        if (scs.Features.Exists(x => x.FeatureName == FeatureName.Evolving))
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
                                        if (scs.Features.Exists(x => x.FeatureName == FeatureName.Tokenization && x.FeatureName != FeatureName.Evolving))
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
                });
                if (tx.TransactionType == TransactionType.NFT_BURN)
                    await WalletContractWork.RunAsync(tx, tx.FromAddress, async () =>
                {
                    var scDataArray = JsonConvert.DeserializeObject<JArray>(tx.Data);
                    var scData = scDataArray[0];
                    //do burn logic here! This is for person giving away or feature actions
                    var scUID = (string?)scData["ContractUID"];
                    var function = (string?)scData["Function"];
                    if (!string.IsNullOrWhiteSpace(function))
                    {
                        if (function == "Burn()")
                        {
                            if (!string.IsNullOrWhiteSpace(scUID))
                            {
                                SmartContractMain.SmartContractData.DeleteSmartContract(scUID);//deletes locally if they burn it.
                            }
                        }
                    }

                });

                if(tx.TransactionType == TransactionType.NFT_SALE)
                {
                    var jobj = JObject.Parse(tx.Data);
                    if (jobj != null)
                    {
                        var function = jobj["Function"]?.ToObject<string?>();

                        if (!string.IsNullOrWhiteSpace(function))
                        {
                            if (function == "Sale_Complete()" || function == "M_Sale_Complete()")
                            {
                                var localFromAddress = AccountData.GetSingleAccount(tx.FromAddress);
                                // This wallet's completion, mined: its bid is used, whatever route the completion took (sent
                                // from this node, signed elsewhere, or relayed by another node), so a re-minted UID cannot
                                // have it paid again.
                                if (localFromAddress != null)
                                    VerifiedXCore.Models.DST.Bid.MarkUsedByCompletion(tx);

                                var scUID = (string?)jobj["ContractUID"];
                                if(scUID != null)
                                    await WalletContractWork.RunAsync(tx, account.Address, async () =>
                                {
                                    var scStateTrei = SmartContractStateTrei.GetSmartContractState(scUID);
                                    if(scStateTrei != null)
                                    {
                                        var locators = scStateTrei.Locators;
                                        var md5List = scStateTrei.MD5List;

                                        SCLogUtility.Log($"NFT Transfer: {scUID}", "BlockTransactionValidatorService.ProcessIncomingTransactions()");

                                        var sc = SmartContractMain.SmartContractData.GetSmartContract(scUID);

                                        if (sc != null)
                                        {
                                            SCLogUtility.Log($"NFT Transfer - SC has been generated.", "BlockTransactionValidatorService.ProcessIncomingTransactions()");
                                            if (localFromAddress == null)
                                            {
                                                if (locators != "NA")
                                                {
                                                    var assetList = await MD5Utility.GetAssetList(md5List);
                                                    var aqResult = AssetQueue.CreateAssetQueueItem(scUID, account.Address, locators, md5List, assetList, AssetQueue.TransferType.Download, true);
                                                    SCLogUtility.Log($"NFT Transfer - Asset Queue items created.", "BlockTransactionValidatorService.ProcessIncomingTransactions()");
                                                }
                                                else
                                                {
                                                    SCLogUtility.Log($"NFT Transfer - No Locators in TX.", "BlockTransactionValidatorService.ProcessIncomingTransactions()");
                                                }
                                            }
                                        }
                                        else
                                        {
                                            SCLogUtility.Log($"NFT XFER LOG -1", "BlockTransactionValidatorService.ProcessIncomingTransactions()");
                                            // Bought by an address here: its copy is not one it was merely sent.
                                            var transferTask = Task.Run(() => { SmartContractMain.SmartContractData.CreateSmartContract(scStateTrei.ContractData, chainUid: scUID, solicited: localFromAddress != null); });
                                            bool isCompletedSuccessfully = transferTask.Wait(TimeSpan.FromMilliseconds(Globals.NFTTimeout * 1000));

                                            if (!isCompletedSuccessfully)
                                            {
                                                SCLogUtility.Log("Failed to decompile smart contract for transfer in time.", "BlockTransactionValidatorService.ProcessIncomingTransactions()");
                                            }
                                            else
                                            {
                                                SCLogUtility.Log($"NFT XFER LOG -2", "BlockTransactionValidatorService.ProcessIncomingTransactions()");
                                                //download files here.
                                                if (localFromAddress != null)
                                                {
                                                    SCLogUtility.Log($"NFT XFER LOG -3", "BlockTransactionValidatorService.ProcessIncomingTransactions()");
                                                    if (!string.IsNullOrEmpty(locators))
                                                    {
                                                        SCLogUtility.Log($"NFT XFER LOG -4", "BlockTransactionValidatorService.ProcessIncomingTransactions()");
                                                        var assetList = await MD5Utility.GetAssetList(md5List);
                                                        var aqResult = AssetQueue.CreateAssetQueueItem(scUID, account.Address, locators, md5List, assetList, AssetQueue.TransferType.Download, true);
                                                    }

                                                }
                                            }
                                        }
                                    }
                                    
                                });
                            }
                        }

                    }
                }

                if (tx.TransactionType == TransactionType.ADNR)
                {
                    var scData = JObject.Parse(tx.Data);

                    var function = (string?)scData["Function"];
                    var name = (string?)scData["Name"];
                    
                    if (!string.IsNullOrWhiteSpace(function))
                    {
                        if (function == "AdnrCreate()")
                        {
                            if (!string.IsNullOrWhiteSpace(name))
                            {
                                if (!name.Contains(".rbx") && !name.Contains(".vfx"))
                                    name = blockHeight < Globals.V4Height ? name + ".rbx" : name + ".vfx";
                                await Account.AddAdnrToAccount(tx.FromAddress, name);
                            }
                        }
                        if (function == "BTCAdnrCreate()")
                        {
                            var btcAddress = (string?)scData["BTCAddress"];

                            if (!string.IsNullOrWhiteSpace(name))
                            {
                                if (!name.Contains(".btc"))
                                    name = name.ToLower() + ".btc";
                                if(btcAddress != null)
                                    await BitcoinAccount.AddAdnrToAccount(btcAddress, name);
                            }
                        }
                        if (function == "BTCAdnrTransfer()")
                        {
                            var BTCFromAddress = (string?)scData["BTCFromAddress"];
                            if(!string.IsNullOrWhiteSpace(BTCFromAddress))
                            {
                                await BitcoinAccount.RemoveAdnrFromAccount(BTCFromAddress);
                            }
                        }
                        if (function == "BTCAdnrDelete()")
                        {
                            var BTCFromAddress = (string?)scData["BTCFromAddress"];
                            if (!string.IsNullOrWhiteSpace(BTCFromAddress))
                            {
                                await BitcoinAccount.RemoveAdnrFromAccount(BTCFromAddress);
                            }
                        }
                        if (function == "AdnrDelete()")
                        {
                            await Account.DeleteAdnrFromAccount(tx.FromAddress);
                        }
                        if (function == "AdnrTransfer()")
                        {
                            await Account.DeleteAdnrFromAccount(tx.FromAddress);
                        }
                    }
                }

                if(tx.TransactionType == TransactionType.DSTR)
                {
                    if(!string.IsNullOrEmpty(tx.Data))
                    {
                        var jobj = JObject.Parse(tx.Data);
                        var function = (string?)jobj["Function"];
                        if (!string.IsNullOrWhiteSpace(function))
                        {
                            if (function == "DecShopCreate()")
                            {
                                DecShop? decshop = jobj["DecShop"]?.ToObject<DecShop>();
                                if (decshop != null)
                                {
                                    var myDecShop = DecShop.GetMyDecShopInfo();
                                    if(myDecShop != null)
                                    {
                                        if (decshop.UniqueId == myDecShop.UniqueId)
                                        {
                                            myDecShop.OriginalBlockHeight = tx.Height;
                                            myDecShop.OriginalTXHash = tx.Hash;
                                            myDecShop.LatestBlockHeight = tx.Height;
                                            myDecShop.LatestTXHash = tx.Hash;
                                            myDecShop.NeedsPublishToNetwork = false;
                                            myDecShop.IsPublished = true;
                                            await DecShop.SaveMyDecShopLocal(myDecShop, false);
                                        }
                                    }
                                }
                            }
                            if (function == "DecShopUpdate()")
                            {
                                DecShop? decshop = jobj["DecShop"]?.ToObject<DecShop>();
                                if (decshop != null)
                                {
                                    var myDecShop = DecShop.GetMyDecShopInfo();
                                    if (myDecShop != null)
                                    {
                                        if (decshop.UniqueId == myDecShop.UniqueId)
                                        {
                                            myDecShop.LatestBlockHeight = tx.Height;
                                            myDecShop.LatestTXHash = tx.Hash;
                                            myDecShop.UpdateTimestamp = TimeUtil.GetTime();
                                            myDecShop.NeedsPublishToNetwork = false;
                                            myDecShop.IsPublished = true;
                                            await DecShop.SaveMyDecShopLocal(myDecShop, false);
                                        }
                                    }
                                }
                            }
                            if (function == "DecShopDelete()")
                            {
                                var myDecShop = DecShop.GetMyDecShopInfo();
                                if (myDecShop != null)
                                {
                                    var uId = (string?)jobj["UniqueId"];
                                    if (!string.IsNullOrEmpty(uId))
                                    {
                                        if(myDecShop.UniqueId == uId)
                                        {
                                            var db = DecShop.DecShopLocalDB();
                                            if(db != null)
                                            {
                                                db.Delete(myDecShop.Id);
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
            }
        }

        #endregion

        #region Process Incoming (to) ReserveTransactions
        public static async Task ProcessIncomingReserveTransactions(Transaction tx, ReserveAccount account, long blockHeight)
        {
            if (tx.TransactionType == TransactionType.TX)
            {
                var isReserveSend = tx.FromAddress.StartsWith("xRBX") ? true : false;

                ReserveAccount.UpdateOnlyBalanceAdd(tx.ToAddress, tx.Amount, isReserveSend);

                var fromAccount = AccountData.GetSingleAccount(tx.FromAddress);
                var fromReserveAccount = ReserveAccount.GetReserveAccountSingle(tx.FromAddress);
                if (fromAccount == null && fromReserveAccount == null)
                {
                    TransactionData.UpdateTxStatusAndHeight(tx, TransactionStatus.Success, blockHeight);
                }
                else
                {
                    //same wallet TX detected. This will ensure the To TX is also added.
                    TransactionData.UpdateTxStatusAndHeight(tx, TransactionStatus.Success, blockHeight, true);
                }

            }
            if (tx.TransactionType == TransactionType.NFT_TX || tx.TransactionType == TransactionType.NFT_SALE)
            {
                string scUID = "";
                string function = "";
                bool skip = false;
                JToken? scData = null;
                JArray? scDataArray = null;
                try
                {
                    scDataArray = JsonConvert.DeserializeObject<JArray>(tx.Data);
                    scData = scDataArray[0];
                    function = (string?)scData["Function"];
                    skip = true;
                }
                catch { }

                try
                {
                    if (!skip)
                    {
                        var jobj = JObject.Parse(tx.Data);
                        function = jobj["Function"]?.ToObject<string?>();
                    }
                }
                catch { }

                if (scDataArray != null && skip)
                {
                    scData = scDataArray[0];
                    if (scData != null)
                    {
                        if (!string.IsNullOrWhiteSpace(function))
                        {
                            if (function == "Transfer()")
                            {
                                var txdata = TransactionData.GetAll();
                                tx.TransactionStatus = tx.FromAddress.StartsWith("xRBX") ? TransactionStatus.Reserved : TransactionStatus.Success;
                                txdata.InsertSafe(tx);
                            }
                        }
                    }
                }

            }
            if (Globals.IsChainSynced == true)//this is here so someone doesn't get spammed with API calls when starting wallet or syncing
            {
                //Call out to custom URL from config file with TX details
                if (!string.IsNullOrWhiteSpace(Globals.APICallURL))
                {
                    APICallURLService.CallURL(tx);
                }
            }
            if (tx.TransactionType != TransactionType.TX)
            {
                if (!Globals.IgnoreIncomingNFTs)
                {

                    if (tx.TransactionType == TransactionType.NFT_TX ||
                        tx.TransactionType == TransactionType.FTKN_TX ||
                        tx.TransactionType == TransactionType.TKNZ_TX ||
                        tx.TransactionType == TransactionType.SC_TX)
                        await WalletContractWork.RunAsync(tx, tx.ToAddress, async () =>
                    {
                        SCLogUtility.Log($"NFT TX Detected (TX): {tx.Hash}", "BlockTransactionValidatorService.ProcessIncomingReserveTransactions()");
                        string function = "";
                        bool skip = false;
                        string data = "";
                        JToken? scData = null;
                        JArray? scDataArray = null;
                        try
                        {
                            scDataArray = JsonConvert.DeserializeObject<JArray>(tx.Data);

                            scData = scDataArray[0];
                            function = (string?)scData["Function"];
                            data = (string?)scData["Data"];
                            skip = true;
                        }
                        catch { }

                        try
                        {
                            if (!skip)
                            {
                                var jobj = JObject.Parse(tx.Data);
                                function = jobj["Function"]?.ToObject<string?>();
                            }
                        }
                        catch { }

                        

                        if (!string.IsNullOrWhiteSpace(function))
                        {
                            switch (function)
                            {
                                case "Transfer()":
                                    if (!string.IsNullOrWhiteSpace(data))
                                    {
                                        var localFromAddress = AccountData.GetSingleAccount(tx.FromAddress);

                                        var locators = (string?)scData["Locators"];
                                        var md5List = (string?)scData["MD5List"];
                                        var scUID = (string?)scData["ContractUID"];

                                        SCLogUtility.Log($"SC Transfer: {scUID}", "BlockTransactionValidatorService.ProcessIncomingReserveTransactions()");

                                        var sc = SmartContractMain.SmartContractData.GetSmartContract(scUID);

                                        // vBTC V2 default-asset mode: never queue beacon downloads for these tokens.
                                        if (Globals.VBTCDefaultAssetOnly && sc?.Features?.Exists(x => x.FeatureName == FeatureName.TokenizationV2) == true)
                                            locators = "NA";

                                        if (sc != null)
                                        {
                                            SCLogUtility.Log($"SC Transfer - SC has been generated.", "BlockTransactionValidatorService.ProcessIncomingReserveTransactions()");
                                            if (localFromAddress == null)
                                            {
                                                if (locators != "NA")
                                                {
                                                    var assetList = await MD5Utility.GetAssetList(md5List);
                                                    var aqResult = AssetQueue.CreateAssetQueueItem(scUID, account.Address, locators, md5List, assetList, AssetQueue.TransferType.Download, true);
                                                    SCLogUtility.Log($"SC Transfer - Asset Queue items created.", "BlockTransactionValidatorService.ProcessIncomingReserveTransactions()");
                                                    //await NFTAssetFileUtility.DownloadAssetFromBeacon(scUID, locators, md5List);
                                                }
                                                else
                                                {
                                                    SCLogUtility.Log($"SC Transfer - No Locators in TX.", "BlockTransactionValidatorService.ProcessIncomingReserveTransactions()");
                                                }
                                            }
                                        }
                                        else
                                        {
                                            var transferTask = Task.Run(() => { SmartContractMain.SmartContractData.CreateSmartContract(data, chainUid: scUID); });
                                            bool isCompletedSuccessfully = transferTask.Wait(TimeSpan.FromMilliseconds(Globals.NFTTimeout * 1000));
                                            //testing
                                            //bool isCompletedSuccessfully = true;
                                            //transferTask.Wait();
                                            if (!isCompletedSuccessfully)
                                            {
                                                SCLogUtility.Log("Failed to decompile smart contract for transfer in time.", "BlockTransactionValidatorService.ProcessIncomingReserveTransactions()");
                                            }
                                            else
                                            {

                                                sc = SmartContractMain.SmartContractData.GetSmartContract(scUID);
                                                if (sc?.Features != null)
                                                {
                                                    if (sc.Features.Exists(x => x.FeatureName == FeatureName.Tokenization) && TokenizedBitcoin.RecordsReceivedContracts)
                                                    {
                                                        await TokenizedBitcoin.SaveSmartContract(sc, null, tx.ToAddress);
                                                    }
                                                }
                                                // vBTC V2 default-asset mode: never queue beacon downloads for these tokens.
                                                if (Globals.VBTCDefaultAssetOnly && sc?.Features?.Exists(x => x.FeatureName == FeatureName.TokenizationV2) == true)
                                                    locators = "NA";
                                                //download files here.
                                                if (localFromAddress == null)
                                                {
                                                    if (locators != "NA")
                                                    {
                                                        var assetList = await MD5Utility.GetAssetList(md5List);
                                                        var aqResult = AssetQueue.CreateAssetQueueItem(scUID, account.Address, locators, md5List, assetList, AssetQueue.TransferType.Download, true);
                                                        //await NFTAssetFileUtility.DownloadAssetFromBeacon(scUID, locators, md5List);
                                                    }

                                                }
                                            }
                                        }

                                        // Asked of the chain, not of the copy: a copy made from the transfer's code does not read the vault's feature.
                                        if (VerifiedXCore.Bitcoin.Services.VBTCService.ChainVaultForRecord(scUID) is { } chainVault)
                                        {
                                            // Ensure the local vBTC V2 record exists for the recipient (insert-only;
                                            // existing rows get owner-synced by StateData.TransferSmartContract).
                                            // Reserve-origin transfers are NOT final for 24h (NextOwner/IsLocked) —
                                            // stamp the current state-trei owner (the reserve), not the recipient;
                                            // the finalize sync flips it at unlock and callback leaves it correct.
                                            // Without this, a called-back transfer left the recipient's record
                                            // claiming ownership (and with it the whole BTC deposit balance).
                                            // The state's owner for any other transfer too: this runs behind the block, and a
                                            // later one may have moved the contract on.
                                            var vbtcLocalOwner = SmartContractStateTrei.GetSmartContractState(scUID)?.OwnerAddress
                                                ?? (tx.FromAddress.StartsWith("xRBX") ? tx.FromAddress : tx.ToAddress);
                                            // Filled from the vault as the chain has it, not from this wallet's copy: a copy can be of
                                            // another contract whose code gave this id.
                                            await VBTCContractV2.SaveSmartContract(chainVault, null, vbtcLocalOwner);
                                            // vBTC V2 default-asset mode: associate the local default logo; no beacon download needed.
                                            if (Globals.VBTCDefaultAssetOnly)
                                                await NFTAssetFileUtility.AssociateDefaultVBTCLogo(scUID);
                                        }

                                    }
                                    break;
                                case "TokenContractOwnerChange()":
                                    {
                                        var jobj = JObject.Parse(tx.Data);

                                        var localFromAddress = AccountData.GetSingleAccount(tx.FromAddress);
                                        var scUID = jobj["ContractUID"]?.ToObject<string?>();

                                        SCLogUtility.Log($"SC Transfer: {scUID}", "BlockTransactionValidatorService.ProcessIncomingReserveTransactions()");

                                        var sc = SmartContractMain.SmartContractData.GetSmartContract(scUID);
                                        if (sc != null)
                                        {

                                        }
                                        else
                                        {
                                            var scState = SmartContractStateTrei.GetSmartContractState(scUID);
                                            if (scState != null)
                                            {
                                                var trill = scState.ContractData;
                                                var transferTask = Task.Run(() => { SmartContractMain.SmartContractData.CreateSmartContract(trill, chainUid: scUID); });
                                                bool isCompletedSuccessfully = transferTask.Wait(TimeSpan.FromMilliseconds(Globals.NFTTimeout * 1000));
                                                //testing
                                                //bool isCompletedSuccessfully = true;
                                                //transferTask.Wait();
                                                if (!isCompletedSuccessfully)
                                                {
                                                    SCLogUtility.Log("Failed to decompile smart contract for transfer in time.", "BlockTransactionValidatorService.ProcessIncomingReserveTransactions()");
                                                }
                                                else
                                                {
                                                    //download files here.

                                                }

                                            }
                                        }
                                        break;
                                    }
                                case "Evolve()":
                                    if (!string.IsNullOrWhiteSpace(data))
                                    {
                                        SCLogUtility.Log($"NFT Evolve: {tx.Hash}", "BlockTransactionValidatorService.ProcessIncomingReserveTransactions()");
                                        var evolveTask = Task.Run(() => { EvolvingFeature.EvolveNFT(tx); });
                                        bool isCompletedSuccessfully = evolveTask.Wait(TimeSpan.FromMilliseconds(Globals.NFTTimeout * 1000));
                                        if (!isCompletedSuccessfully)
                                        {
                                            SCLogUtility.Log("Failed to decompile smart contract for evolve in time.", "BlockTransactionValidatorService.ProcessIncomingReserveTransactions() - line 224");
                                        }
                                    }
                                    break;
                                case "Devolve()":
                                    if (!string.IsNullOrWhiteSpace(data))
                                    {
                                        SCLogUtility.Log($"NFT Devolve: {tx.Hash}", "BlockTransactionValidatorService.ProcessIncomingReserveTransactions()");
                                        var devolveTask = Task.Run(() => { EvolvingFeature.DevolveNFT(tx); });
                                        bool isCompletedSuccessfully = devolveTask.Wait(TimeSpan.FromMilliseconds(Globals.NFTTimeout * 1000));
                                        if (!isCompletedSuccessfully)
                                        {
                                            SCLogUtility.Log("Failed to decompile smart contract for devolve in time.", "BlockTransactionValidatorService.ProcessIncomingReserveTransactions() - line 235");
                                        }
                                    }
                                    break;
                                case "ChangeEvolveStateSpecific()":
                                    if (!string.IsNullOrWhiteSpace(data))
                                    {
                                        SCLogUtility.Log($"NFT ChangeEvolveStateSpecific: {tx.Hash}", "BlockTransactionValidatorService.ProcessIncomingReserveTransactions()");
                                        var evoSpecificTask = Task.Run(() => { EvolvingFeature.EvolveToSpecificStateNFT(tx); });
                                        bool isCompletedSuccessfully = evoSpecificTask.Wait(TimeSpan.FromMilliseconds(Globals.NFTTimeout * 1000));
                                        if (!isCompletedSuccessfully)
                                        {
                                            SCLogUtility.Log("Failed to decompile smart contract for evo/devo specific in time.", "BlockTransactionValidatorService.ProcessIncomingReserveTransactions() - line 246");
                                        }
                                    }
                                    break;
                                case "TransferCoin()":
                                    {
                                        var scUID = (string?)scData["ContractUID"];

                                        var scState = SmartContractStateTrei.GetSmartContractState(scUID);

                                        if (scState != null)
                                        {
                                            var transferTask = Task.Run(() => { SmartContractMain.SmartContractData.CreateSmartContract(scState.ContractData, chainUid: scUID); });
                                            bool isCompletedSuccessfully = transferTask.Wait(TimeSpan.FromMilliseconds(Globals.NFTTimeout * 1000));
                                            //testing
                                            //bool isCompletedSuccessfully = true;
                                            //transferTask.Wait();
                                            if (!isCompletedSuccessfully)
                                            {
                                                SCLogUtility.Log("Failed to decompile smart contract for transfer in time.", "BlockValidatorService.ValidateBlock()");
                                            }
                                            else
                                            {
                                                var sc = SmartContractMain.SmartContractData.GetSmartContract(scUID);
                                                if (sc?.Features != null)
                                                {
                                                    if (sc.Features.Exists(x => x.FeatureName == FeatureName.Tokenization))
                                                    {
                                                        await TokenizedBitcoin.SaveSmartContractCoinTransfer(sc, tx.ToAddress);

                                                        await Bitcoin.Bitcoin.TransferCoinAudit(scUID);

                                                        var postAuditTknz = await TokenizedBitcoin.GetTokenizedBitcoin(scUID);

                                                        if (VerifiedXCore.Bitcoin.Attestation.VaultLedgerStore.HasRows(scState))
                                                        {
                                                            var balanceList = VerifiedXCore.Bitcoin.Attestation.VaultLedgerStore.Rows(scState).ToList();
                                                            if (balanceList.Any())
                                                            {
                                                                var stateBalance = balanceList.Sum(x => x.Amount);
                                                                var totalBalance = postAuditTknz.Balance;
                                                                if (stateBalance > totalBalance)
                                                                {
                                                                    var txdata = TransactionData.GetAll();
                                                                    tx.TransactionStatus = TransactionStatus.Invalid;
                                                                    txdata.UpdateSafe(tx);

                                                                    //Delete because its invalid.
                                                                    TokenizedBitcoin.DeleteSmartContract(scUID);
                                                                }
                                                            }
                                                        }
                                                    }
                                                }
                                            }
                                        }


                                        break;
                                    }
                                default:
                                    break;
                            }
                        }
                    });
                }

                // vBTC V2 balance transfer received by a reserve account (deposit direction).
                // Deposits apply immediately — the reserve lifecycle (deferred apply, unlock
                // delay, callback) governs the OUTBOUND direction, handled via the generic
                // reserve pipeline. Record-keeping only here; balances live in the state trei.
                // Mirrors the normal-account handling in ProcessIncomingTransactions.
                if (tx.TransactionType == TransactionType.VBTC_V2_TRANSFER)
                {
                    try
                    {
                        var jobj = JObject.Parse(tx.Data);

                        // Multi-contract transfer variant received by a reserve account: same
                        // record-keeping as the single shape, per input contract (the sender is
                        // never xRBX — the validator rejects reserve multi senders — so the
                        // credit applied immediately at state-apply).
                        if (jobj["Function"]?.ToObject<string?>() == Bitcoin.Services.VBTCService.MultiTransferFunction)
                        {
                            var multiInputs = jobj["Inputs"]?.ToObject<List<VBTCV2MultiTransferInput>?>();
                            var txdataMulti = TransactionData.GetAll();
                            if (multiInputs == null || !multiInputs.Any() ||
                                multiInputs.Any(x => string.IsNullOrEmpty(x.SCUID) || SmartContractStateTrei.GetSmartContractState(x.SCUID) == null))
                            {
                                SCLogUtility.Log($"VBTC_V2_TRANSFER (multi) to reserve account failed: Missing/unknown inputs. TX: {tx.Hash}",
                                    "BlockTransactionValidatorService.ProcessIncomingReserveTransactions()");
                                tx.TransactionStatus = TransactionStatus.Invalid;
                                txdataMulti.InsertSafe(tx);
                                return;
                            }

                            tx.TransactionStatus = TransactionStatus.Success;
                            txdataMulti.InsertSafe(tx);

                            foreach (var input in multiInputs)
                                await WalletContractWork.RunAsync(tx, tx.ToAddress, async () =>
                            {
                                try
                                {
                                    var scStateMulti = SmartContractStateTrei.GetSmartContractState(input.SCUID);
                                    var scMainRecMulti = AccountData.ReadForRestore(scStateMulti.SmartContractUID, scStateMulti.ContractData);
                                    if (scMainRecMulti?.Features?.Exists(x => x.FeatureName == FeatureName.TokenizationV2) == true
                                        && VerifiedXCore.Bitcoin.Services.VBTCService.WalletMayCreateVaultRecord(input.SCUID, scStateMulti.ContractData))
                                    {
                                        SmartContractMain.SmartContractData.SaveReadCopy(scMainRecMulti, input.SCUID, scStateMulti.ContractData);
                                        await VBTCContractV2.SaveSmartContractTransfer(scMainRecMulti, tx.ToAddress);
                                        if (Globals.VBTCDefaultAssetOnly)
                                            await NFTAssetFileUtility.AssociateDefaultVBTCLogo(input.SCUID);
                                    }
                                }
                                catch (Exception recEx)
                                {
                                    ErrorLogUtility.LogError($"Failed to save local vBTC V2 contract records on reserve multi receive. SCUID: {input.SCUID}. Error: {recEx.Message}",
                                        "BlockTransactionValidatorService.ProcessIncomingReserveTransactions()");
                                }
                            });
                            return;
                        }

                        var scUID = jobj["ContractUID"]?.ToObject<string?>();
                        var fromAddress = jobj["FromAddress"]?.ToObject<string?>();
                        var toAddress = jobj["ToAddress"]?.ToObject<string?>();
                        var amount = jobj["Amount"]?.ToObject<decimal?>();

                        var txdata = TransactionData.GetAll();

                        if (string.IsNullOrEmpty(scUID) || string.IsNullOrEmpty(fromAddress) ||
                            string.IsNullOrEmpty(toAddress) || !amount.HasValue)
                        {
                            SCLogUtility.Log($"VBTC_V2_TRANSFER to reserve account failed: Missing required fields. TX: {tx.Hash}",
                                "BlockTransactionValidatorService.ProcessIncomingReserveTransactions()");
                            tx.TransactionStatus = TransactionStatus.Invalid;
                            txdata.InsertSafe(tx);
                        }
                        else
                        {
                            var scStateTrei = SmartContractStateTrei.GetSmartContractState(scUID);
                            if (scStateTrei == null)
                            {
                                SCLogUtility.Log($"VBTC_V2_TRANSFER to reserve account failed: Contract not found in state trei - {scUID}",
                                    "BlockTransactionValidatorService.ProcessIncomingReserveTransactions()");
                                tx.TransactionStatus = TransactionStatus.Invalid;
                                txdata.InsertSafe(tx);
                            }
                            else
                            {
                                tx.TransactionStatus = TransactionStatus.Success;
                                txdata.InsertSafe(tx);

                                // Ensure local contract records exist so the reserve wallet can see this contract.
                                await WalletContractWork.RunAsync(tx, tx.ToAddress, async () =>
                                {
                                    var scMainRec = AccountData.ReadForRestore(scStateTrei.SmartContractUID, scStateTrei.ContractData);
                                    if (scMainRec?.Features?.Exists(x => x.FeatureName == FeatureName.TokenizationV2) == true
                                        && VerifiedXCore.Bitcoin.Services.VBTCService.WalletMayCreateVaultRecord(scUID, scStateTrei.ContractData))
                                    {
                                        SmartContractMain.SmartContractData.SaveReadCopy(scMainRec, scUID, scStateTrei.ContractData);
                                        await VBTCContractV2.SaveSmartContractTransfer(scMainRec, tx.ToAddress);
                                        if (Globals.VBTCDefaultAssetOnly)
                                            await NFTAssetFileUtility.AssociateDefaultVBTCLogo(scUID);
                                    }
                                });
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        ErrorLogUtility.LogError($"Failed to process VBTC_V2_TRANSFER to reserve account. TX: {tx.Hash}. Error: {ex.Message}",
                            "BlockTransactionValidatorService.ProcessIncomingReserveTransactions()");
                    }
                }

                if (tx.TransactionType == TransactionType.ADNR)
                {
                    var scData = JObject.Parse(tx.Data);

                    if (scData != null)
                    {
                        var function = (string?)scData["Function"];
                        if (!string.IsNullOrWhiteSpace(function))
                        {
                            if (function == "AdnrTransfer()")
                            {
                                await Account.TransferAdnrToAccount(tx.FromAddress, tx.ToAddress);
                            }
                        }
                    }
                }
            }
        }

        #endregion

        #region Process Outgoing (from) Reserve Transactions

        public static async Task ProcessOutgoingReserveTransaction(Transaction tx, ReserveAccount account, long blockHeight)
        {
            // Shallow-clone before negating: `tx` is the same instance still sitting in
            // block.Transactions, and the incoming pass re-iterates that list — mutating
            // it in place gave same-wallet recipients negative-amount/fee rows.
            var fromTx = new Transaction
            {
                Hash = tx.Hash,
                ToAddress = tx.ToAddress,
                FromAddress = tx.FromAddress,
                Amount = tx.Amount * -1M,
                Fee = tx.Fee * -1M,
                Nonce = tx.Nonce,
                Timestamp = tx.Timestamp,
                Data = tx.Data,
                UnlockTime = tx.UnlockTime,
                Signature = tx.Signature,
                Height = tx.Height,
                TransactionType = tx.TransactionType,
                TransactionRating = tx.TransactionRating,
                TransactionStatus = tx.TransactionStatus
            };

            var status = tx.TransactionType == TransactionType.RESERVE ? TransactionStatus.Success : TransactionStatus.Reserved;
            TransactionData.UpdateTxStatusAndHeight(fromTx, status, blockHeight);

            if (tx.TransactionType != TransactionType.TX)
            {
                if (tx.TransactionType == TransactionType.NFT_TX ||
                    tx.TransactionType == TransactionType.FTKN_TX ||
                    tx.TransactionType == TransactionType.TKNZ_TX ||
                    tx.TransactionType == TransactionType.SC_TX)
                    await WalletContractWork.RunAsync(tx, tx.FromAddress, async () =>
                {
                    var scDataArray = JsonConvert.DeserializeObject<JArray>(tx.Data);
                    var scData = scDataArray[0];

                    //do transfer logic here! This is for person giving away or feature actions
                    var scUID = (string?)scData["ContractUID"];
                    var function = (string?)scData["Function"];

                    if (!string.IsNullOrWhiteSpace(function))
                    {
                        if (function == "Transfer()" || function == "TokenContractOwnerChange()")
                        {
                            if (!string.IsNullOrWhiteSpace(scUID))
                            {
                                var scStateTreiRec = SmartContractStateTrei.GetSmartContractState(scUID);
                                var scs = SmartContractMain.SmartContractData.GetSmartContract(scUID);

                                if (scs != null)
                                {
                                    if (scs.Features != null)
                                    {
                                        if (scs.Features.Exists(x => x.FeatureName == FeatureName.Evolving))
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
                });

                if (tx.TransactionType == TransactionType.RESERVE)
                {
                    try
                    {
                        if (tx.Data != null)
                        {
                            var jobj = JObject.Parse(tx.Data);
                            var function = (string?)jobj["Function"];

                            if (function == "Register()")
                            {
                                account.IsNetworkProtected = true;
                                ReserveAccount.SaveReserveAccount(account);
                            }
                            if (function == "CallBack()")
                                await WalletContractWork.RunAsync(tx, tx.FromAddress, async () =>
                            {
                                var callBackHash = (string?)jobj["Hash"];
                                if (callBackHash != null)
                                {
                                    var localTX = TransactionData.GetTxByHash(callBackHash);
                                    // vBTC V2 balance transfers carry flat-JObject data and have no local
                                    // SC to restore (the deferred ledger never moved; statuses are flipped
                                    // by StateData.CallBackReserveAccountTx). Skip the SC-restore block —
                                    // the JArray parse below throws on their data shape.
                                    if(localTX != null && localTX.TransactionType != TransactionType.VBTC_V2_TRANSFER)
                                    {
                                        var scDataArray = JsonConvert.DeserializeObject<JArray>(localTX.Data);
                                        var scData = scDataArray[0];
                                        var scUID = (string?)scData["ContractUID"];

                                        if(scUID != null)
                                        {
                                            var scState = SmartContractStateTrei.GetSmartContractState(scUID);
                                            if (scState != null)
                                            {
                                                var data = scState.ContractData;
                                                if (data != null)
                                                {
                                                    var sc = SmartContractMain.SmartContractData.GetSmartContract(scUID);
                                                    if (sc == null)
                                                    {
                                                        var transferTask = Task.Run(() => { SmartContractMain.SmartContractData.CreateSmartContract(data, chainUid: scUID); });
                                                        bool isCompletedSuccessfully = transferTask.Wait(TimeSpan.FromMilliseconds(Globals.NFTTimeout * 1000));

                                                        if (!isCompletedSuccessfully)
                                                        {
                                                            SCLogUtility.Log("Failed to decompile smart contract for transfer in time.", "BlockTransactionValidatorService.ProcessOutgoingReserveTransaction()");
                                                        }
                                                    }
                                                    else
                                                    {
                                                        SCLogUtility.Log("SC was not null. Contract already exist.", "BlockTransactionValidatorService.ProcessOutgoingReserveTransaction()");
                                                    }

                                                    // vBTC V2 contract: recreate the local record if missing so a
                                                    // called-back contract transfer restores the reserve node's
                                                    // full vBTC footprint, not just the base SC.
                                                    try
                                                    {
                                                        var scMainRec = AccountData.ReadForRestore(scState.SmartContractUID, data);
                                                        if (scMainRec?.Features?.Exists(x => x.FeatureName == FeatureName.TokenizationV2) == true &&
                                                            VBTCContractV2.GetContract(scUID) == null &&
                                                            VerifiedXCore.Bitcoin.Services.VBTCService.WalletMayCreateVaultRecord(scUID, data))
                                                        {
                                                            await VBTCContractV2.SaveSmartContract(scMainRec, null, scState.OwnerAddress);
                                                        }
                                                    }
                                                    catch (Exception vbtcEx)
                                                    {
                                                        ErrorLogUtility.LogError($"Failed to restore vBTC V2 record on callback. SCUID: {scUID}. Error: {vbtcEx.Message}", "BlockTransactionValidatorService.ProcessOutgoingReserveTransaction()");
                                                    }
                                                }
                                                else
                                                {
                                                    SCLogUtility.Log("SC Data from TX was null.", "BlockTransactionValidatorService.ProcessOutgoingReserveTransaction()");
                                                }
                                            }
                                            else
                                            {
                                                SCLogUtility.Log("SC State Trei Rec was null.", "BlockTransactionValidatorService.ProcessOutgoingReserveTransaction()");
                                            }
                                        }
                                        else
                                        {
                                            SCLogUtility.Log("SCUID from TX was null.", "BlockTransactionValidatorService.ProcessOutgoingReserveTransaction()");
                                        }
                                    }
                                    else
                                    {
                                        SCLogUtility.Log("Original TX was null.", "BlockTransactionValidatorService.ProcessOutgoingReserveTransaction()");
                                    }
                                }
                            });
                            if (function == "Recover()")
                            {
                                var rAccount = ReserveAccount.GetReserveAccountSingle(tx.FromAddress);
                                if (rAccount != null)
                                {
                                    rAccount.AvailableBalance = 0.0M;
                                    rAccount.LockedBalance = 0.0M;
                                    ReserveAccount.SaveReserveAccount(rAccount);
                                }
                            }
                            if (function == "Recover()")
                                await WalletContractWork.RunAsync(tx, tx.FromAddress, async () =>
                            {
                                // Local cleanup: the recovery sweep re-owned this address's contracts
                                // and vBTC balances in the state trei. Remove the seized wallet's local
                                // footprint so it stops rendering assets it no longer controls.
                                try
                                {
                                    var seizedVbtc = VBTCContractV2.GetContractsByOwner(tx.FromAddress);
                                    if (seizedVbtc != null)
                                    {
                                        foreach (var seizedContract in seizedVbtc)
                                        {
                                            VBTCContractV2.DeleteContract(seizedContract.SmartContractUID);
                                            SmartContractMain.SmartContractData.DeleteSmartContract(seizedContract.SmartContractUID);
                                        }
                                    }

                                    // Prune any remaining local SCs whose state-trei owner left this
                                    // wallet (same logic that otherwise only runs at startup).
                                    await StartupService.UpdateSCOwnership();
                                }
                                catch (Exception recEx)
                                {
                                    ErrorLogUtility.LogError($"Failed local cleanup after Recover() for {tx.FromAddress}. Error: {recEx.Message}", "BlockTransactionValidatorService.ProcessOutgoingReserveTransaction()");
                                }
                            });

                        }
                    }
                    catch(Exception ex)
                    {
                        ErrorLogUtility.LogError($"Error performing callback function. Error: {ex.ToString()}", "BlockTransactionValidatorService.ProcessOutgoingReserveTransaction()");
                    }
                }
            }


        }

        #endregion
    }
}
