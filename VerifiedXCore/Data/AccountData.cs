using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using VerifiedXCore.Models;
using VerifiedXCore.EllipticCurve;
using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using VerifiedXCore.Utilities;
using VerifiedXCore.Extensions;
using Spectre.Console;
using VerifiedXCore.Services;
using VerifiedXCore.Models.SmartContracts;
using System.Net.NetworkInformation;
using System.Net;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;

namespace VerifiedXCore.Data
{
    public static class AccountData
    {
		/// <summary>Null when the wallet is encrypted and not unlocked (NEW-01 follow-up).</summary>
		public static Account? CreateNewAccount(bool skipSave = false)
        {
			Account account = new Account();
			var accountMade = false;
			var refused = false;
			while(accountMade == false)
            {
				try
				{
					PrivateKey privateKey = new PrivateKey();
					var privKeySecretHex = privateKey.secret.ToString("x");
					var pubKey = privateKey.publicKey();

					account.PrivateKey = privKeySecretHex;
					account.PublicKey = "04" + ByteToHex(pubKey.toString());
					account.Balance = 0.00M;
					account.Address = GetHumanAddress(account.PublicKey);

					var sig = Ecdsa.sign("test", privateKey);
					var verify = Ecdsa.verify("test", sig, privateKey.publicKey());

                    if (verify == true)
                    {
						if (!skipSave)
						{
							// NEW-01 (follow-up): same rule as imports — in an encrypted wallet the key is encrypted (and
							// its keystore record saved) before the account is stored; while locked, no address is made.
							bool sealedOk = true;
							if (Globals.IsWalletEncrypted == true)
							{
								// A failure here must end the loop (refuse), not retry forever with new keys.
								try { sealedOk = WalletEncryptionService.EncryptImportedAccount(account).GetAwaiter().GetResult(); }
								catch (Exception encEx) { sealedOk = false; ErrorLogUtility.LogError($"Sealing the new key failed: {encEx}", "AccountData.CreateNewAccount()"); }
							}
							if (!sealedOk)
								refused = true;
							else
								AddToAccount(account);
						}
						accountMade = true;
					}
				}
                catch (Exception ex)
                {
                    ErrorLogUtility.LogError($"Unknown Error: {ex.ToString()}", "AccountData.CreateNewAccount()");
                }
            }

			if (refused)
			{
				ErrorLogUtility.LogError("New address refused: the wallet is encrypted and not unlocked with its password.", "AccountData.CreateNewAccount()");
				return null;
			}

			return account;
		}

        public static Account GenerateArbiterSigningAccount(string validatorPrivateKey)
        {
            Account account = new Account();
            var accountMade = false;
            while (accountMade == false)
            {
                try
                {
                    BigInteger b1 = BigInteger.Parse(validatorPrivateKey, NumberStyles.AllowHexSpecifier);
					b1 = b1 * 2;
                    PrivateKey privateKey = new PrivateKey("secp256k1", b1);

                    var privKeySecretHex = privateKey.secret.ToString("x");
                    var pubKey = privateKey.publicKey();

                    account.PrivateKey = privKeySecretHex;
                    account.PublicKey = "04" + ByteToHex(pubKey.toString());
                    account.Balance = 0.00M;
                    account.Address = GetHumanAddress(account.PublicKey);

                    var sig = Ecdsa.sign("test", privateKey);
                    var verify = Ecdsa.verify("test", sig, privateKey.publicKey());

					if (verify)
						accountMade = true;
                }
                catch (Exception ex)
                {
                    ErrorLogUtility.LogError($"Unknown Error: {ex.ToString()}", "AccountData.GenerateArbiterSigningAccount()");
                }
            }

            return account;
        }

        /// <summary>
        /// Imports an externally supplied private key (CLI restore, ImportPrivateKey API, privkey= argument).
        ///
        /// VX-11: the key is parsed as an UNSIGNED scalar and range-checked (1..n-1). The previous parse read a
        /// leading 8–f as negative and imported roughly half of all externally generated keys as a different
        /// address. That derivation is kept, frozen, as <see cref="RestoreAccountLegacy"/>:
        /// - <paramref name="legacy"/> = true forces it (for a key imported into an older wallet whose address has
        ///   no visible on-chain history yet);
        /// - otherwise, if the legacy derivation gives a different address that HAS on-chain history, that
        ///   account is restored as well, so funds sent to a previously mis-imported address stay reachable.
        ///   The returned account's <see cref="Account.AlsoRestoredLegacyAddress"/> names it.
        /// </summary>
        /// <summary>Null when the import was refused (encrypted wallet not unlocked with its password).</summary>
        public static async Task<Account?> RestoreAccount(string privKey, bool rescanForTx = false, bool skipSave = false, bool legacy = false)
        {
            if (legacy)
                return await RestoreAccountLegacy(privKey, rescanForTx, skipSave);

            Account account = new Account();
            try
            {
                if (!KeyParsing.TryParseExternalPrivateKeyHex(privKey, out var scalar, out var parseError))
                {
                    Console.WriteLine($"Account restore failed. {parseError}");
                    return account;
                }

                PrivateKey privateKey = new PrivateKey("secp256k1", scalar);
                account.PrivateKey = privateKey.secret.ToString("x"); // positive: the stored-key parses read it unchanged
                account.PublicKey = "04" + ByteToHex(privateKey.publicKey().toString());
                account.Address = GetHumanAddress(account.PublicKey);

                // NEW-01 (follow-up): a refused import is reported as a failure, not returned as if it were stored.
                if (!await FinishRestore(account, rescanForTx, skipSave))
                    return null;

                // Legacy compatibility (owner-approved): restore the address an older wallet derived from this
                // same key too, when it has on-chain history — never silently pick only one.
                var legacyAddress = KeyParsing.LegacyAddressIfDifferent(privKey);
                if (legacyAddress != null && legacyAddress != account.Address && HasOnChainFootprint(legacyAddress))
                {
                    var legacyAccount = await RestoreAccountLegacy(privKey, rescanForTx, skipSave);
                    if (legacyAccount?.Address == legacyAddress)
                    {
                        account.AlsoRestoredLegacyAddress = legacyAddress;
                        Console.WriteLine($"Note: this key was previously imported by an older wallet as {legacyAddress}. " +
                                          $"Both {account.Address} and {legacyAddress} have been restored.");
                        LogUtility.Log($"VX-11 legacy address {legacyAddress} restored alongside {account.Address}", "AccountData.RestoreAccount()");
                    }
                }
            }
            catch (Exception)
            {
                //restore failed
                Console.WriteLine("Account restore failed. Not a valid private key");
            }

            return account;
        }

        /// <summary>
        /// VX-11: the PRE-FIX import derivation, FROZEN. It reads a leading 8–f hex digit as negative, exactly as
        /// wallets did before the fix, so it reproduces the address such a wallet derived for a key. Only for
        /// restoring those addresses; do not change the parse.
        /// </summary>
        public static async Task<Account?> RestoreAccountLegacy(string privKey, bool rescanForTx = false, bool skipSave = false)
        {
            Account account = new Account();
            try
            {
                BigInteger b1 = KeyParsing.ParseLegacy(KeyParsing.LegacyDigits(privKey)); //legacy: signed hex parse
                PrivateKey privateKey = new PrivateKey("secp256k1", b1);
                var privKeySecretHex = privateKey.secret.ToString("x");
                var pubKey = privateKey.publicKey();

                account.PrivateKey = privKeySecretHex;
                account.PublicKey = "04" + ByteToHex(pubKey.toString());
                account.Address = GetHumanAddress(account.PublicKey);

                if (!await FinishRestore(account, rescanForTx, skipSave))
                    return null; // NEW-01 (follow-up): refused import
            }
            catch (Exception)
            {
                //restore failed
                Console.WriteLine("Account restore failed. Not a valid private key");
            }

            return account;
        }

        /// <summary>VX-11: true when an address has any on-chain trace (state record, ADNR, or an owned contract).</summary>
        public static bool HasOnChainFootprint(string address)
        {
            try
            {
                var state = StateData.GetSpecificAccountStateTrei(address);
                if (state != null && (state.Balance != 0M || state.Nonce > 0 || state.LockedBalance != 0M || (state.TokenAccounts?.Count ?? 0) > 0))
                    return true;
                if (Adnr.GetAdnr(address) != null)
                    return true;
                return SmartContractStateTrei.GetSmartContractsOwnedByAddress(address)?.Any() == true;
            }
            catch { return false; }
        }

        /// <summary>Shared tail of every key restore: balance/ADNR lookup and (unless skipSave) persistence.</summary>
        /// <summary>False when the import was refused (encrypted wallet not unlocked with its password).</summary>
        private static async Task<bool> FinishRestore(Account account, bool rescanForTx, bool skipSave)
        {
            //Update balance from state trei
            var accountState = StateData.GetSpecificAccountStateTrei(account.Address);
            var adnrState = Adnr.GetAdnr(account.Address);

            account.ADNR = adnrState != null ? adnrState : null;
            account.Balance = accountState != null ? accountState.Balance : 0M;

            if(!skipSave)
            {
                var accountCheck = AccountData.GetSingleAccount(account.Address);
                if (accountCheck != null)
                    await RestoreSmartContractsForAddress(account.Address);
                if (accountCheck == null)
                {
                    // NEW-01 (follow-up): in an encrypted wallet the key is encrypted (and its keystore record saved)
                    // BEFORE the account is stored; with the wallet locked the import is refused rather than stored in
                    // plaintext (e.g. privkey= at startup without encpass=).
                    if (Globals.IsWalletEncrypted == true && !await WalletEncryptionService.EncryptImportedAccount(account))
                    {
                        var refusal = $"Import of {account.Address} refused: the wallet is encrypted and the key could not be sealed (wallet locked or password not verified, or a keystore record for this address that opens to a different key). Unlock it (or start with encpass=) and import again.";
                        Console.WriteLine(refusal);
                        ErrorLogUtility.LogError(refusal, "AccountData.FinishRestore()");
                        return false;
                    }
                    // Contract records only once the import is accepted (a refused import wrote them anyway).
                    await RestoreSmartContractsForAddress(account.Address);
                    AddToAccount(account); //only add if not already in accounts
                    if (rescanForTx == true)
                    {
                        //fire and forget
                        _ = Task.Run(() => BlockchainRescanUtility.RescanForTransactions(account.Address));
                    }
                }
            }
            return true;
        }

		/// <summary>
		/// Restores all locally-tracked smart contract records for an address from the state trei:
		/// owned/minter-managed contracts (incl. vBTC V1/V2 wallet records) plus contracts where the
		/// address holds a tokenization balance. Shared by normal, HD, and reserve account restores.
		/// </summary>
		/// <summary>
		/// A stored contract read for a wallet's restore, within a budget of its own (ContractReadScope): a body that grows
		/// with the date could hold the node for tens of seconds. Over a limit it fails as an unreadable body does, and the
		/// restore passes over it.
		/// </summary>
		internal static SmartContractMain ReadForRestore(string scUID, string contractData)
		{
			using var scope = VerifiedXCore.Trillium.ContractReadScope.Begin((Globals.LastBlock?.Height ?? 0) + 1, VerifiedXCore.Trillium.ContractReadScope.ForItself);
			return SmartContractMain.ReadStored(scUID, contractData);
		}

		/// <remarks><paramref name="onlyMissing"/>: a contract this wallet already holds a copy of is not read again; what is kept beside that copy (a vault's own record) is saved from it where it is missing, and no code is run again to know whether it is (VBTCService.VaultWithoutRecord), nor code that could not be read a while ago.</remarks>
		public static async Task RestoreSmartContractsForAddress(string address, bool onlyMissing = false)
		{
			var scs = SmartContractStateTrei.OwnedOrManagedInTheStoresEyes(address);
			SmartContractMain? Read(SmartContractStateTrei sc) => onlyMissing
				? VerifiedXCore.Bitcoin.Services.VBTCService.ReadWithoutCopy(sc.SmartContractUID, sc.ContractData)
				: ReadForRestore(sc.SmartContractUID, sc.ContractData);
			SmartContractMain? VaultToRecord(SmartContractStateTrei sc) => onlyMissing
				? VerifiedXCore.Bitcoin.Services.VBTCService.VaultWithoutRecord(sc.SmartContractUID, sc.ContractData)
				: VerifiedXCore.Bitcoin.Services.VBTCService.ChainVaultForRecord(sc.SmartContractUID, sc.ContractData);

			if (scs.Count() > 0)
			{
				foreach (var sc in scs)
				{
					try
					{
						var held = onlyMissing ? SmartContractMain.SmartContractData.GetSmartContract(sc.SmartContractUID) : null;
						if ((held ?? Read(sc)) is not { } scMain) continue;

						// vBTC contracts are always MinterManaged, but a minter who transferred
						// ownership away has no remaining role — only restore for the state-trei owner.
						// A retained token balance is picked up by the balance pass below.
						bool isVbtc = scMain.Features?.Any(x => x.FeatureName == FeatureName.Tokenization || x.FeatureName == FeatureName.TokenizationV2) == true;
						if (isVbtc && sc.OwnerAddress != address)
							continue;

						if (sc.MinterManaged == true)
						{
							if (sc.MinterAddress == address)
							{
								scMain.IsMinter = true;
							}
						}

						// Kept under the chain's id, its texts within the size of a copy (SaveReadCopy); what follows takes the copy kept.
						if (held == null)
						{
							if (SmartContractMain.SmartContractData.SaveReadCopy(scMain, sc.SmartContractUID, sc.ContractData, solicited: sc.MinterAddress == address) is not { } kept) continue;
							scMain = kept;
						}

						if (scMain.Features != null)
						{
							var tokenizedBitcoinFeature = scMain.Features.Where(x => x.FeatureName == FeatureName.Tokenization).FirstOrDefault();
							if (tokenizedBitcoinFeature != null && TokenizedBitcoin.RecordsReceivedContracts)
							{
								await TokenizedBitcoin.SaveSmartContract(scMain, null, address);
							}

						}

						// vBTC V2 restoration
						// Asked of the chain, and filled from the vault as the chain has it, not from this wallet's copy (held), which can
						// lack the feature or be of another contract whose code gave this id.
						if (VaultToRecord(sc) is { } chainVault)
						{
							await VBTCContractV2.SaveSmartContract(chainVault, null, address);
						}
					}
					catch (Exception ex)
					{
						ErrorLogUtility.LogError($"Failed to import Smart contract during account restore. SCUID: {sc.SmartContractUID}", "AccountData.RestoreSmartContractsForAddress()");
					}
				}
			}

			// Check for smart contracts where this address has a tokenization balance
			var contractsWithBalance = SmartContractStateTrei.WithLedgerNaming(address);

			if (contractsWithBalance.Any())
			{
				foreach (var sc in SmartContractStateTrei.OneByOne(contractsWithBalance))
				{
					// Skip only if actually restored as owner above — a minter-matched contract
					// that was transferred away must still fall through to the balance check.
					if (scs.Any(x => x.SmartContractUID == sc.SmartContractUID && x.OwnerAddress == address))
						continue;

					try
					{
						if (!VerifiedXCore.Bitcoin.Attestation.VaultLedgerStore.HasLedger(sc))
							continue;
						// Calculate balance for this address
						var transactions = VerifiedXCore.Bitcoin.Attestation.VaultLedgerStore.Rows(sc).Where(tx =>
							tx.ToAddress == address || tx.FromAddress == address).ToList();
						var balance = transactions.Sum(x => x.Amount);

						// Only import if balance is greater than zero
						if (balance <= 0)
							continue;

						var held = onlyMissing ? SmartContractMain.SmartContractData.GetSmartContract(sc.SmartContractUID) : null;
						if ((held ?? Read(sc)) is not { } scMain) continue;

						if (held == null) // as above
						{
							if (SmartContractMain.SmartContractData.SaveReadCopy(scMain, sc.SmartContractUID, sc.ContractData) is not { } kept) continue;
							scMain = kept;
						}
						// A copy kept without its texts has no features: what the V1 record needs is read from the chain's contract.
						if (scMain.TextsOnChain && VerifiedXCore.Bitcoin.Services.VBTCService.IsVbtcV1Contract(sc))
							scMain = SmartContractMain.SmartContractData.ForV1Record(ReadForRestore(sc.SmartContractUID, sc.ContractData), sc.SmartContractUID);

						if (scMain.Features != null)
						{
							var tokenizedBitcoinFeature = scMain.Features.Where(x => x.FeatureName == FeatureName.Tokenization).FirstOrDefault();
							// After the V1 retirement too, for a contract the chain reads as V1 that this account holds a balance in:
							// its frozen balance is still shown (no V1 action is taken from that height).
							if (tokenizedBitcoinFeature != null && (TokenizedBitcoin.RecordsReceivedContracts || VerifiedXCore.Bitcoin.Services.VBTCService.IsVbtcV1Contract(sc)))
							{
								await TokenizedBitcoin.SaveSmartContractCoinTransfer(scMain, address, null);

								// Update the balance for the restored token
								var tokenDb = TokenizedBitcoin.GetDb();
								var token = tokenDb.FindOne(x => x.SmartContractUID == scMain.SmartContractUID && x.RBXAddress == address);
								if (token != null)
								{
									token.Balance = balance;
									await tokenDb.UpdateSafeAsync(token);
								}
							}

						}

						// vBTC V2 balance restoration
						// FIND-001 FIX: Only ensure the canonical contract record exists.
						// Token balances are tracked in SmartContractStateTrei.SCStateTreiTokenizationTXes,
						// not in holder-specific VBTCContractV2 records.
						if (VaultToRecord(sc) is { } chainVault) // as above
						{
							await VBTCContractV2.SaveSmartContractTransfer(chainVault, address, null); // from the chain's vault, as above
							// Note: Balance is not updated here as it's tracked in SmartContractStateTrei
						}
					}
					catch (Exception ex)
					{
						ErrorLogUtility.LogError($"Failed to import Smart contract with tokenization balance during account restore. SCUID: {sc.SmartContractUID}", "AccountData.RestoreSmartContractsForAddress()");
					}
				}
			}
		}

		/// <summary>
		/// Derives the VFX address for an HD private key (zero-padded like RestoreHDAccount)
		/// without saving anything — used by the mnemonic-restore address scan.
		/// </summary>
		public static string GetAddressFromHDKey(string privKey)
		{
			var privateKeyZeroPad = "00" + privKey.Replace(" ", "");
			BigInteger b1 = BigInteger.Parse(privateKeyZeroPad, NumberStyles.AllowHexSpecifier);
			PrivateKey privateKey = new PrivateKey("secp256k1", b1);
			var pubKey = privateKey.publicKey();
			return GetHumanAddress("04" + ByteToHex(pubKey.toString()));
		}

		/// <summary>Null in an encrypted wallet: HD keys are stored unencrypted (NEW-01 follow-up).</summary>
		public static async Task<Account?> RestoreHDAccount(string privKey)
		{
			if (Globals.IsWalletEncrypted)
				return null;
			Account account = new Account();
			try
			{
				var privateKeyMod = privKey.Replace(" ", ""); //remove any accidental spaces
				var privateKeyZeroPad = "00" + privateKeyMod;
				BigInteger b1 = BigInteger.Parse(privateKeyZeroPad, NumberStyles.AllowHexSpecifier);//converts hex private key into big int.
				PrivateKey privateKey = new PrivateKey("secp256k1", b1);
				var privKeySecretHex = privateKey.secret.ToString("x");
				var pubKey = privateKey.publicKey();

				account.PrivateKey = privateKeyZeroPad;
				account.PublicKey = "04" + ByteToHex(pubKey.toString());
				account.Address = GetHumanAddress(account.PublicKey);
				//Update balance from state trei
				var accountState = StateData.GetSpecificAccountStateTrei(account.Address);
				var adnrState = Adnr.GetAdnr(account.Address);
				account.ADNR = adnrState != null ? adnrState : null;
				account.Balance = accountState != null ? accountState.Balance : 0M;

				var validators = Validators.Validator.GetAll();
				var validator = validators.FindOne(x => x.Address == account.Address);
				var accounts = AccountData.GetAccounts();
				var accountsValidating = accounts.FindOne(x => x.IsValidating == true);
				if (accountsValidating == null)
				{
					if (validator != null)
					{

					}
				}

				await RestoreSmartContractsForAddress(account.Address);

				var accountCheck = AccountData.GetSingleAccount(account.Address);
				if (accountCheck == null)
				{
					AddToAccount(account); //only add if not already in accounts
				}
			}
			catch (Exception ex)
			{
				//restore failed
				Console.WriteLine("Account restore failed. Not a valid private key");
			}

			//Now need to scan to check for transactions  - feature coming soon.

			return account;
		}

		public static PrivateKey GetPrivateKey(Account account)
        {
            BigInteger b1 = BigInteger.Parse(account.GetKey, NumberStyles.AllowHexSpecifier);//converts hex private key into big int.
            PrivateKey privateKey = new PrivateKey("secp256k1", b1);

			return privateKey;
		}
		public static void PrintWalletAccounts()
        {
			Console.Clear();
			var accounts = GetAccounts();
			var reserveAccounts = ReserveAccount.GetReserveAccounts();

            var accountList = accounts.FindAll().ToList();
			
			if (accountList.Count() > 0)
            {
				Console.Clear();
				Console.SetCursorPosition(Console.CursorLeft, Console.CursorTop);

				AnsiConsole.Write(
				new FigletText("VFX Accounts")
				.Centered()
				.Color(Color.Green));

				var table = new Table();

				table.Title("[yellow]VFX Wallet Accounts[/]").Centered();
				table.AddColumn(new TableColumn(new Panel("Address")));
				table.AddColumn(new TableColumn(new Panel("Balance"))).Centered();

				accountList.ForEach(x => {
					table.AddRow($"[blue]{x.Address}[/]", $"[green]{x.Balance}[/]");
				});

				if(reserveAccounts?.Count() > 0)
				{
                    reserveAccounts.ForEach(x => {
                        table.AddRow($"[purple]{x.Address}[/]", $"[green]{x.AvailableBalance}[/]");
                    });
                }

				table.Border(TableBorder.Rounded);

				AnsiConsole.Write(table);

                Console.WriteLine("Please type /menu to return to mainscreen.");
            }
			else
            {
				StartupService.MainMenu(true);
            }

		}
		public static void WalletInfo(Account account)
		{
			Console.Clear();
			Console.WriteLine("\n\n\nYour Wallet");
			Console.WriteLine("======================");
			Console.WriteLine("\nAddress :\n{0}", account.Address);
			Console.WriteLine("\nPublic Key (Uncompressed):\n{0}", account.PublicKey);
			// VX-11: print the canonical 64-digit form (the scalar actually used), which imports correctly anywhere.
			string printedKey;
			try { printedKey = KeyParsing.CanonicalKeyHexFromStored(account.GetKey); } catch { printedKey = account.GetKey; }
			Console.WriteLine("\nPrivate Key:\n{0}", printedKey);
			Console.WriteLine("\n - - - - - - - - - - - - - - - - - - - - - - ");
			Console.WriteLine("*** Be sure to save private key!                   ***");
			Console.WriteLine("*** Use your private key to restore account!       ***");
		}
		public static void AddToAccount(Account account) => VerifiedXCore.Utilities.SafeTask.Forget(AddToAccountAsync(account), "AccountData.AddToAccount");

		private static async Task AddToAccountAsync(Account account)
		{
			var accountList = GetAccounts();
			// VX-11: dedupe by ADDRESS. The key text can differ for the same key ("0ff…" vs "ff…"), while the
			// canonical and legacy accounts of one import string are different addresses and must coexist.
			var accountCheck = accountList.FindOne(x => x.Address == account.Address);

			//This is checking in the event the user is restoring an account, and not creating a brand new one.
			if(accountCheck == null)
            {
				await accountList.InsertSafeAsync(account);
     //           if (Globals.IsWalletEncrypted == true)
     //           {
					//var result = await WalletEncryptionService.EncryptWallet(account, true);
     //           }
            }
            else
            {
				//do nothing as account is already in table. They are attempting to restore a key that already exist.
            }
		}
	public static async Task UpdateLocalBalance(string address, decimal amount)
        {
		using var step = VerifiedXCore.Services.NodeShutdown.BeginSendStep(null);
		var accountList = GetAccounts();
		var localAccount = accountList.FindOne(x => x.Address == address);
		
		// Check if account exists in local wallet before updating balance
		if (localAccount == null)
		{
			// Account not found - this can happen with arbiter signing addresses
			// that are generated programmatically and not stored in the wallet
			return;
		}
		
            if (amount < 0M)
                amount = amount * -1.0M;

            localAccount.Balance -= amount;

		await accountList.UpdateSafeAsync(localAccount);
	}
	public static async Task UpdateLocalBalanceSub(string address, decimal amount)
	{
		var accountList = GetAccounts();
		var localAccount = accountList.FindOne(x => x.Address == address);
		
		// Check if account exists in local wallet before updating balance
		if (localAccount == null)
		{
			// Account not found - this can happen with arbiter signing addresses
			// that are generated programmatically and not stored in the wallet
			return;
		}
		
		localAccount.Balance += amount;

		await accountList.UpdateSafeAsync(localAccount);
		await accountList.UpdateSafeAsync(localAccount);
	}

	public static async Task UpdateLocalBalanceAdd(string address, decimal amount, bool isReserveSend = false)
	{
		var accountList = GetAccounts();
		var localAccount = accountList.FindOne(x => x.Address == address);
		
		// Check if account exists in local wallet before updating balance
		if (localAccount == null)
		{
			// Account not found - this can happen with arbiter signing addresses
			// that are generated programmatically and not stored in the wallet
			return;
		}
		
		if (amount < 0M)
			amount = amount * -1.0M;

		if(isReserveSend)
		{
                localAccount.LockedBalance += amount;
            }
		else
		{
                localAccount.Balance += amount;
            }
		

		await accountList.UpdateSafeAsync(localAccount);
	}
		public static LiteDB.ILiteCollection<Account> GetAccounts()
		{
            try
            {
				var accounts = DbContext.DB_Wallet.GetCollection<Account>(DbContext.RSRV_ACCOUNTS);				
				return accounts;
			}
			catch(Exception ex)
            {				
				ErrorLogUtility.LogError(ex.ToString(), "AccountData.GetAccounts()");
				return null;
			}			
		}

		public static IEnumerable<Account> GetAccountsWithBalance()
		{
			var accounts = DbContext.DB_Wallet.GetCollection<Account>(DbContext.RSRV_ACCOUNTS);
			var accountsWithBal = accounts.Find(x => x.Balance > 0);

			return accountsWithBal;
		}
		public static IEnumerable<Account> GetAccountsWithBalanceForAdnr()
		{
			var accounts = DbContext.DB_Wallet.GetCollection<Account>(DbContext.RSRV_ACCOUNTS);
			var accountsWithBal = accounts.Find(x => x.Balance >= 1.00M);

			return accountsWithBal;
		}
		public static IEnumerable<Account> GetAccountsWithAdnr()
		{
			var accounts = DbContext.DB_Wallet.GetCollection<Account>(DbContext.RSRV_ACCOUNTS);
			var accountsWithAdnr = accounts.Find(x => x.ADNR != null);

			return accountsWithAdnr;
		}
		public static IEnumerable<Account> GetPossibleValidatorAccounts()
		{
			var accounts = DbContext.DB_Wallet.GetCollection<Account>(DbContext.RSRV_ACCOUNTS);
			var accountsWithBal = accounts.Find(x => x.Balance >= ValidatorService.ValidatorRequiredAmount());

			return accountsWithBal;
		}

		public static Account GetLocalValidator()
		{
			var accounts = DbContext.DB_Wallet.GetCollection<Account>(DbContext.RSRV_ACCOUNTS);
			var accountsWithBal = accounts.FindOne(x => x.IsValidating == true);

			return accountsWithBal;
		}

		public static Account? GetSingleAccount(string humanAddress)
        {
			var account = new Account();
			var accounts = DbContext.DB_Wallet.GetCollection<Account>(DbContext.RSRV_ACCOUNTS);
			account = accounts.FindOne(x => x.Address == humanAddress);

			if(account == null)
            {
				return null;//This means a null account was found. This should never happen, but just in case the DB is erased or some other memory issue.
            }
			return account;
		}

		public static string GetHumanAddress(string pubKeyHash)
        {
			byte[] PubKey = KeyBytes(pubKeyHash);
			byte[] PubKeySha = Sha256(PubKey);
			byte[] PubKeyShaRIPE = RipeMD160(PubKeySha);
			byte[] PreHashWNetwork = AppendReserveBlockNetwork(PubKeyShaRIPE, Globals.AddressPrefix);//This will create Address starting with 'R'
			byte[] PublicHash = Sha256(PreHashWNetwork);
			byte[] PublicHashHash = Sha256(PublicHash);
			byte[] Address = ConcatAddress(PreHashWNetwork, PublicHashHash);
			return Base58Encode(Address); //Returns human readable address starting with an 'R'
        }

        /// <summary>
        /// A public key as the draw reads it: the bytes GetHumanAddress makes the address from (it takes capitals and blanks
        /// too), in small letters. A block's draw answer is judged by the key that signed it, written the same way
        /// (BlockVersionUtility.Version4Rules). A text that is no key comes back as it is: it draws for nobody.
        /// </summary>
        public static string KeyInSmallLetters(string publicKey)
        {
            if (publicKey == null || publicKey.Length > 2 * 65)
                return publicKey;
            try { return ByteToHex(KeyBytes(publicKey)); }
            catch (Exception) { return publicKey; }
        }

        /// <summary>The bytes of a public key, read one way for its address and for its draw.</summary>
        private static byte[] KeyBytes(string publicKey) => HexToByte(publicKey);

        public static string ByteToHex(byte[] pubkey)
        {
            return Convert.ToHexString(pubkey).ToLower();
        }
		public static byte[] HexToByte(string HexString)
		{
			if (HexString.Length % 2 != 0)
				throw new Exception("Invalid HEX");
			byte[] retArray = new byte[HexString.Length / 2];
			for (int i = 0; i < retArray.Length; ++i)
			{
				retArray[i] = byte.Parse(HexString.Substring(i * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
			}
			return retArray;
		}
		public static byte[] Sha256(byte[] array)
		{
			SHA256Managed hashstring = new SHA256Managed();
			return hashstring.ComputeHash(array);
		}

		public static byte[] RipeMD160(byte[] array)
		{
			RIPEMD160Managed hashstring = new RIPEMD160Managed();
			return hashstring.ComputeHash(array);
		}

		public static byte[] AppendReserveBlockNetwork(byte[] RipeHash, byte Network)
		{
			byte[] extended = new byte[RipeHash.Length + 1];
			extended[0] = (byte)Network;
			Array.Copy(RipeHash, 0, extended, 1, RipeHash.Length);
			return extended;
		}
		public static byte[] ConcatAddress(byte[] RipeHash, byte[] Checksum)
		{
			byte[] ret = new byte[RipeHash.Length + 4];
			Array.Copy(RipeHash, ret, RipeHash.Length);
			Array.Copy(Checksum, 0, ret, RipeHash.Length, 4);
			return ret;
		}
		
		public static string Base58Encode(byte[] array)
		{
			const string ALPHABET = "123456789ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz";
			string retString = string.Empty;
			BigInteger encodeSize = ALPHABET.Length;
			BigInteger arrayToInt = 0;

			for (int i = 0; i < array.Length; ++i)
			{
				arrayToInt = arrayToInt * 256 + array[i];
			}

			while (arrayToInt > 0)
			{
				int rem = (int)(arrayToInt % encodeSize);
				arrayToInt /= encodeSize;
				retString = ALPHABET[rem] + retString;
			}

			for (int i = 0; i < array.Length && array[i] == 0; ++i)
				retString = ALPHABET[0] + retString;
			return retString;
		}
	}
}
