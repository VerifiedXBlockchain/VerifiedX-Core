using Newtonsoft.Json;
using VerifiedXCore.Data;
using VerifiedXCore.EllipticCurve;
using VerifiedXCore.Models;
using VerifiedXCore.P2P;
using VerifiedXCore.Utilities;
using System.Globalization;
using System.Numerics;
using System.Text;

namespace VerifiedXCore.Services
{
    public static class WalletService
    {
        public static async Task StartSend()
        {
            try
            {
                Console.Clear();
                var accountList = AccountData.GetAccountsWithBalance();
                var accountNumberList = new Dictionary<string, Account>();

                if (accountList.Count() > 0)
                {
                    int count = 1;
                    accountList.ToList().ForEach(x => {
                        accountNumberList.Add(count.ToString(), x);
                        Console.WriteLine("********************************************************************");
                        Console.WriteLine("Please choose an address below by typing its # and pressing enter.");

                        Console.WriteLine("\n #" + count.ToString());
                        Console.WriteLine("\nAddress :\n{0}", x.Address);
                        Console.WriteLine("\nAccount Balance:\n{0}", x.Balance);
                        count++;
                    });
                    string? walletChoice = "";
                    walletChoice = await ReadLineUtility.ReadLine();
                    while (string.IsNullOrEmpty(walletChoice))
                    {
                        Console.WriteLine("Entry not recognized. Please try it again. Sorry for trouble!");
                        walletChoice = await ReadLineUtility.ReadLine();
                    }
                    var wallet = accountNumberList[walletChoice];
                    Console.WriteLine("********************************************************************");

                    Console.WriteLine("From Address address:");
                    string fromAddress = wallet.Address;
                    Console.WriteLine(fromAddress);

                    Console.WriteLine("\nPlease enter the recipient address!:");
                    string? toAddress = await ReadLineUtility.ReadLine();

                    Console.WriteLine("\nPlease enter the amount (number)!:");
                    string? strAmount = await ReadLineUtility.ReadLine();

                    if (string.IsNullOrEmpty(fromAddress) ||
                    string.IsNullOrEmpty(toAddress) ||
                    string.IsNullOrEmpty(strAmount))
                    {

                        Console.WriteLine("\n\nError! Please input all fields: sender, recipient, and the amount.\n");
                        return;
                    }


                    var addrCheck = AddressValidateUtility.ValidateAddress(toAddress);


                    if (addrCheck == false)
                    {
                        Console.WriteLine("\nError! You have entered an invalid VFX Address!");
                        return;
                    }

                    decimal amount = new decimal();

                    try
                    {
                        amount = decimal.Parse(strAmount);
                    }
                    catch
                    {
                        Console.WriteLine("\nError! You have entered an incorrect value for  the amount!");
                        return;
                    }

                    //RWCjeJ1pcwEqRS9ksgQs3987x78WVYsaFT
                    var result = await SendTXOut(fromAddress, toAddress, amount);
                    Console.WriteLine(result);
                }

                else
                {
                    StartupService.MainMenu();
                    Console.WriteLine("No wallets found with a balance.");
                }
            }
            catch(Exception ex)
            {
                Console.WriteLine(ex.ToString());
            }
            
        }

        public static async Task BalanceRectify()
        {
            var accountDb = AccountData.GetAccounts();
            var reserveDb = ReserveAccount.GetReserveAccountsDb();

            if (accountDb == null)
                return;

            if(reserveDb == null) 
                return;

            var accountList = accountDb.FindAll().ToList();
            var reserveAccountList = reserveDb.FindAll().ToList();

            if(accountList.Count > 0)
            {
                foreach ( var account in accountList)
                {
                    bool save = false;
                    var stateAccount = StateData.GetSpecificAccountStateTrei(account.Address);
                    if(stateAccount == null) continue;

                    if(stateAccount.Balance != account.Balance) 
                    {
                        account.Balance = stateAccount.Balance;
                        save = true;
                    }

                    if(stateAccount.LockedBalance != account.LockedBalance)
                    {
                        account.LockedBalance = stateAccount.LockedBalance;
                        save = true;
                    }

                    var (balance, locked) = (account.Balance, account.LockedBalance);
                    if(save) { accountDb.UpdateManySafe(x => new Account { Balance = balance, LockedBalance = locked }, x => x.Id == account.Id); } // what else is in the row may have changed since it was read
                    save = false;
                }
            }

            if (reserveAccountList.Count > 0)
            {
                foreach (var account in reserveAccountList)
                {
                    bool save = false;
                    var stateAccount = StateData.GetSpecificAccountStateTrei(account.Address);
                    if (stateAccount == null) continue;

                    if (stateAccount.Balance != account.AvailableBalance)
                    {
                        account.AvailableBalance = stateAccount.Balance;
                        save = true;
                    }

                    if (stateAccount.LockedBalance != account.LockedBalance)
                    {
                        account.LockedBalance = stateAccount.LockedBalance;
                        save = true;
                    }

                    if (save) { reserveDb.UpdateSafe(account); }
                    save = false;
                }
            }
        }

        /// <summary>
        /// A replacement only displaces the original once nonces are enforced (TXHeightRule4): before that, the original
        /// stays in every pool and both can be mined, so the replacement would pay its recipient a second time.
        /// </summary>
        public static bool ReplaceByFeeIsActive() => Globals.LastBlock.Height > Globals.TXHeightRule4;

        public static async Task<string> SendTXOutRBF(string FromAddress, string ToAddress, decimal Amount, decimal NewFee, string ReplacingTxHash)
        {
            if (!ReplaceByFeeIsActive())
                return JsonConvert.SerializeObject(new { Result = "Fail", Message = "Replace-by-fee is not available until nonce rules are active. The original transaction stays pending." });

            string output = "Bad TX Format... Please Try Again";
            var account = AccountData.GetSingleAccount(FromAddress);
            if (account == null)
            {
                output = "Bad Account Information or Null Account Info";
                return output;
            }

            ToAddress = ToAddress.ToAddressNormalize();

            // Get original TX from mempool to extract nonce
            var mempool = TransactionData.GetPool();
            var originalTx = mempool.FindOne(x => x.Hash == ReplacingTxHash);
            if (originalTx == null)
            {
                output = JsonConvert.SerializeObject(new { Result = "Fail", Message = "Original transaction not found in mempool" });
                return output;
            }

            // Verify new fee > original fee
            if (NewFee <= originalTx.Fee)
            {
                output = JsonConvert.SerializeObject(new { Result = "Fail", Message = $"New fee ({NewFee}) must be higher than original fee ({originalTx.Fee})" });
                return output;
            }

            var nTx = new Transaction
            {
                Timestamp = TimeUtil.GetTime(),
                FromAddress = FromAddress,
                ToAddress = ToAddress,
                Amount = LedgerIntegrityRules.SpellForNextBlock(Amount, legacy: Amount),
                Fee = LedgerIntegrityRules.SpellForNextBlock(NewFee, legacy: NewFee),
                Nonce = originalTx.Nonce, // Use same nonce as original TX
                TransactionType = TransactionType.TX,
                Data = $"[RBF:{ReplacingTxHash}]" // RBF marker with original hash
            };

            nTx.Build();

            //balance check on funds
            var senderBalance = AccountStateTrei.GetAccountBalance(account.Address);
            if ((nTx.Amount + nTx.Fee) > senderBalance)
            {
                output = "Insufficient Funds. You have: " + senderBalance.ToString() + " VFX on the network and the total was: " + (nTx.Amount + nTx.Fee).ToString() + " VFX";
                Console.WriteLine("\\nError! Sender ({0}) don't have enough balance!", account.Address);
                Console.WriteLine("Sender ({0}) balance is {1}", account.Address, senderBalance);
                return output;
            }

            BigInteger b1 = BigInteger.Parse(account.GetKey, NumberStyles.AllowHexSpecifier);
            PrivateKey privateKey = new PrivateKey("secp256k1", b1);

            var txHash = nTx.Hash;
            var signature = SignatureService.CreateSignature(txHash, privateKey, account.PublicKey);
            if (signature == "ERROR")
            {
                return "ERROR! There was an error signing your transaction. Please verify private key belongs to public address.";
            }

            nTx.Signature = signature;

            try
            {
                nTx.ToAddress = nTx.ToAddress.ToAddressNormalize();
                nTx.Amount = nTx.Amount.ToNormalizeDecimal();

                var result = await TransactionValidatorService.VerifyTX(nTx);
                if (result.Item1 == true)
                {
                    if (nTx.TransactionRating == null)
                    {
                        var rating = await TransactionRatingService.GetTransactionRating(nTx);
                        nTx.TransactionRating = rating;
                    }

                    nTx.TransactionStatus = TransactionStatus.Pending;
                    await SendTransaction(nTx, account);

                    // Update original TX status locally
                    var localTxDb = TransactionData.GetAll();
                    var localOriginalTx = localTxDb.FindOne(x => x.Hash == ReplacingTxHash);
                    if (localOriginalTx != null)
                    {
                        localOriginalTx.TransactionStatus = TransactionStatus.ReplacedByFee;
                        localTxDb.UpdateSafe(localOriginalTx);
                    }

                    output = JsonConvert.SerializeObject(new { Result = "Success", Message = $"RBF transaction has been broadcasted.", NewHash = nTx.Hash, ReplacedHash = ReplacingTxHash });
                }
                else
                {
                    output = JsonConvert.SerializeObject(new { Result = "Fail", Message = $"Transaction was not verified. Error: {result.Item2}" });
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("Error: {0}", ex.ToString());
            }

            return output;
        }

        public static async Task<string> SendTXOut(string FromAddress, string ToAddress, decimal Amount, TransactionType tranType = TransactionType.TX)
        {
            string output = "Bad TX Format... Please Try Again";
            var account = AccountData.GetSingleAccount(FromAddress);
            if (account == null)
            {
                output = "Bad Account Information or Null Account Info";
                return output;
            }

            ToAddress = ToAddress.ToAddressNormalize();

            var nTx = new Transaction
            {
                Timestamp = TimeUtil.GetTime(),
                FromAddress = FromAddress,
                ToAddress = ToAddress,
                Amount = LedgerIntegrityRules.SpellForNextBlock(Amount, legacy: Amount + 0.0M),
                Fee = 0, 
                Nonce = AccountStateTrei.GetNextNonce(FromAddress), 
                TransactionType = tranType,
            };

            //Calculate fee for tx.
            nTx.Fee = FeeCalcService.CalculateTXFee(nTx);

            nTx.Build();

            //balance check on funds
            //This will change to state trei.
            var senderBalance = AccountStateTrei.GetAccountBalance(account.Address);
            if ((nTx.Amount + nTx.Fee) > senderBalance)
            {
                output = "Insufficient Funds. You have: " + senderBalance.ToString() + " VFX on the network and the total was: " + (nTx.Amount + nTx.Fee).ToString() + " VFX";
                Console.WriteLine("\nError! Sender ({0}) don't have enough balance!", account.Address);
                Console.WriteLine("Sender ({0}) balance is {1}", account.Address, senderBalance);
                return output;
            }

            BigInteger b1 = BigInteger.Parse(account.GetKey, NumberStyles.AllowHexSpecifier);//converts hex private key into big int.
            PrivateKey privateKey = new PrivateKey("secp256k1", b1);

            var txHash = nTx.Hash;
            var signature = SignatureService.CreateSignature(txHash, privateKey, account.PublicKey);
            if (signature == "ERROR")
            {
                return "ERROR! There was an error signing your transaction. Please verify private key belongs to public address.";
            }

            nTx.Signature = signature; //sigScript  = signature + '.' (this is a split char) + pubKey in Base58 format


            try
            {
                nTx.ToAddress = nTx.ToAddress.ToAddressNormalize();
                nTx.Amount = nTx.Amount.ToNormalizeDecimal();

                var twSkipVerify = nTx.TransactionType == TransactionType.TKNZ_WD_OWNER ? true : false;
                var result = !twSkipVerify ? await TransactionValidatorService.VerifyTX(nTx) : await TransactionValidatorService.VerifyTX(nTx, false, false, true);
                if (result.Item1 == true)
                {
                    if (nTx.TransactionRating == null)
                    {
                        var rating = await TransactionRatingService.GetTransactionRating(nTx);
                        nTx.TransactionRating = rating;
                    }

                    nTx.TransactionStatus = TransactionStatus.Pending;
                    await SendTransaction(nTx, account);

                    output = JsonConvert.SerializeObject(new { Result = "Success", Message = $"Transaction has been broadcasted.", Hash = nTx.Hash });
                }
                else
                {
                    output = JsonConvert.SerializeObject(new { Result = "Fail", Message = $"Transaction was not verified. Error: {result.Item2}" });
                }
            }
            catch(Exception ex)
            {
                Console.WriteLine("Error: {0}", ex.ToString());
            }

            return output;
        }

        private static async Task<bool> VerifyTX(Transaction txRequest, Account account)
        {
            bool txResult = false;

            var txJsonSize = JsonConvert.SerializeObject(txRequest);
            var size = txJsonSize.Length;

            if (size > (1024 * 3))
            {
                return txResult;
            }

            var newTxn = new Transaction()
            {
                Timestamp = txRequest.Timestamp,
                FromAddress = txRequest.FromAddress,
                ToAddress = txRequest.ToAddress,
                Amount = txRequest.Amount,
                Fee = txRequest.Fee,
                Nonce = txRequest.Nonce,
                Data = txRequest.Data,
                UnlockTime = txRequest.UnlockTime,
            };

            newTxn.Build();

            if(!newTxn.Hash.Equals(txRequest.Hash))
            {
                return txResult;
            }
            
            var txExist = Globals.MemBlocks.ContainsKey(txRequest.Hash);
            if (txExist)
            {
                return txResult;
            }

            //If we get here that means the hash test passed above.
            var isTxValid = SignatureService.VerifySignature(txRequest.FromAddress, txRequest.Hash, txRequest.Signature);
            if(isTxValid)
            {
                txResult = true;
            }
            else
            {
                return txResult;
            }

            if(txRequest.TransactionRating == null)
            {
                var rating = await TransactionRatingService.GetTransactionRating(txRequest);
                txRequest.TransactionRating = rating;
            }

            txRequest.TransactionStatus = TransactionStatus.Pending;

            if (account.IsValidating == true && (account.Balance - (newTxn.Fee + newTxn.Amount) < ValidatorService.ValidatorRequiredAmount()))
            {
                var validator = Validators.Validator.GetAll().FindOne(x => x.Address.ToLower() == newTxn.FromAddress.ToLower());
                using var send = NodeShutdown.BeginSend();
                ValidatorService.StopValidating(validator);
                await TransactionData.AddToPool(txRequest);
                await TransactionData.AddTxToWallet(txRequest, true);
                await AccountData.UpdateLocalBalance(newTxn.FromAddress, (newTxn.Fee + newTxn.Amount));
                await P2PClient.SendTXMempool(txRequest);//send out to mempool
            }
            else if(account.IsValidating)
            {
                using var send = NodeShutdown.BeginSend();
                await TransactionData.AddToPool(txRequest);
                await TransactionData.AddTxToWallet(txRequest, true);
                await AccountData.UpdateLocalBalance(newTxn.FromAddress, (newTxn.Fee + newTxn.Amount));
                await P2PValidatorClient.SendTXMempool(txRequest);//send directly to adjs
            }
            else
            {
                using var send = NodeShutdown.BeginSend();
                await TransactionData.AddToPool(txRequest);
                await TransactionData.AddTxToWallet(txRequest, true);
                await AccountData.UpdateLocalBalance(newTxn.FromAddress, (newTxn.Fee + newTxn.Amount));
                await P2PClient.SendTXMempool(txRequest);//send out to mempool
            }

            //Return verification result.
            return txResult;


        }

        public static async Task SendTransaction(Transaction txRequest, Account account, decimal? specialAmount = null)
        {
            if (account.IsValidating == true && (account.Balance - (txRequest.Fee + txRequest.Amount) < ValidatorService.ValidatorRequiredAmount()))
            {
                var validator = Validators.Validator.GetAll().FindOne(x => x.Address.ToLower() == txRequest.FromAddress.ToLower());
                using var send = NodeShutdown.BeginSend();
                ValidatorService.StopValidating(validator);
                await TransactionData.AddToPool(txRequest);
                await TransactionData.AddTxToWallet(txRequest, true);
                await AccountData.UpdateLocalBalance(txRequest.FromAddress, specialAmount == null ? (txRequest.Fee + txRequest.Amount) : specialAmount.Value);
                await P2PClient.SendTXMempool(txRequest);//send out to mempool
            }
            else if (account.IsValidating)
            {
                using var send = NodeShutdown.BeginSend();
                await TransactionData.AddToPool(txRequest);
                await TransactionData.AddTxToWallet(txRequest, true);
                await AccountData.UpdateLocalBalance(txRequest.FromAddress, specialAmount == null ? (txRequest.Fee + txRequest.Amount) : specialAmount.Value);
                await P2PValidatorClient.SendTXMempool(txRequest);//send directly to adjs
            }
            else
            {
                using var send = NodeShutdown.BeginSend();
                await TransactionData.AddToPool(txRequest);
                await TransactionData.AddTxToWallet(txRequest, true);
                await AccountData.UpdateLocalBalance(txRequest.FromAddress, specialAmount == null ? (txRequest.Fee + txRequest.Amount) : specialAmount.Value);
                await P2PClient.SendTXMempool(txRequest);//send out to mempool
            }
        }

        public static async Task SendReserveTransaction(Transaction txRequest, ReserveAccount account, bool noLockUp = false)
        {
            if(!string.IsNullOrEmpty(Globals.ValidatorAddress))
            {
                using var send = NodeShutdown.BeginSend();
                await TransactionData.AddToPool(txRequest);
                await TransactionData.AddTxToWallet(txRequest, true);
                if (txRequest.TransactionType == TransactionType.RESERVE || noLockUp)
                {
                    ReserveAccount.UpdateOnlyBalance(txRequest.FromAddress, (txRequest.Fee + txRequest.Amount));
                }
                else
                {
                    ReserveAccount.UpdateLocalBalance(txRequest.FromAddress, (txRequest.Fee + txRequest.Amount), txRequest.Amount);
                }
                await P2PValidatorClient.SendTXMempool(txRequest);//send directly to adjs
            }
            else
            {
                using var send = NodeShutdown.BeginSend();
                await TransactionData.AddToPool(txRequest);
                await TransactionData.AddTxToWallet(txRequest, true);
                if(txRequest.TransactionType == TransactionType.RESERVE || noLockUp)
                {
                    ReserveAccount.UpdateOnlyBalance(txRequest.FromAddress, (txRequest.Fee + txRequest.Amount));
                }
                else
                {
                    ReserveAccount.UpdateLocalBalance(txRequest.FromAddress, (txRequest.Fee + txRequest.Amount), txRequest.Amount);
                }
                await P2PClient.SendTXMempool(txRequest);//send out to mempool
            }
        }
    }
}
