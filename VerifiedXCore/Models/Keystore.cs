using VerifiedXCore.Data;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Spectre.Console;

namespace VerifiedXCore.Models
{
    public class Keystore
    {
        public int Id { get; set; }
        public string PrivateKey { set; get; }
        public string PublicKey { set; get; }
        public string Address { get; set; }
        public string Key { get; set; }
        public bool IsUsed { get; set; }

        #region GetKeystore()
        public static LiteDB.ILiteCollection<Keystore>? GetKeystore()
        {
            try
            {
                var keystore = DbContext.DB_Keystore.GetCollection<Keystore>(DbContext.RSRV_KEYSTORE);
                return keystore;
            }
            catch (Exception ex)
            {                
                ErrorLogUtility.LogError(ex.ToString(), "Keystore.GetKeystore()");
                return null;
            }

        }
        #endregion

        #region Keystore Count Check
        public static async Task<int> KeystoreCheck()
        {
            var keystores = GetKeystore();
            var availKeys = keystores.Find(x => x.IsUsed == false).ToList().Count();

            return availKeys;
        }
        #endregion

        #region Get Unused Keystore
        public static async Task<Account>? GetNextKeystore()
        {
            var keystores = GetKeystore();
            if(keystores != null)
            {
                var keystore = keystores.FindOne(x => x.IsUsed == false);
                var accounts = AccountData.GetAccounts();
                if(accounts != null)
                {
                    var check = accounts.FindOne(x => x.Address == keystore.Address);
                    if(check == null)
                    {
                        Account account = new Account {
                            Address = keystore.Address,
                            Balance = 0.00M,
                            PrivateKey = keystore.PrivateKey,
                            PublicKey = keystore.PublicKey
                        };

                        KeyRows.Save(DbContext.DB_Wallet, () => accounts.Insert(account));
                        keystore.IsUsed = true;
                        KeyRows.SaveChange(DbContext.DB_Keystore, () => keystores.Update(keystore));

                        return account;
                    }
                }
            }

            return null;
            
        }
       
        #endregion

        #region SaveKeystore(Keystore keystoreData)
        /// <summary>
        /// Saves the record that opens an account's key. Returns once it is on disk (<see cref="KeyRows"/>), and throws when it
        /// is not. A record the address has already is kept, and the new one dropped.
        /// </summary>
        public static void SaveKeystore(Keystore keystoreData) => KeyRows.Save(DbContext.DB_Keystore, () =>
        {
            var keystore = DbContext.DB_Keystore.GetCollection<Keystore>(DbContext.RSRV_KEYSTORE);
            if (keystore.FindOne(x => x.Address == keystoreData.Address) == null) keystore.Insert(keystoreData);
        });
        #endregion

        #region BulkSaveKeystore(List<Keystore> keystoreDataList)
        public static string BulkSaveKeystore(List<Keystore> keystoreDataList)
        {
            var keystore = GetKeystore();
            if (keystore == null)
            {
                ErrorLogUtility.LogError("GetKeystore() returned a null value.", "Keystore.BulkSaveKeystore()");
            }
            else
            {
                keystore.InsertBulkSafe(keystoreDataList);
            }
            return "Error Saving Keystore";
        }
        #endregion

        #region DeleteKeystore(string address)
        public static void DeleteKeystore(string address)
        {
            var keystore = GetKeystore();
            if (keystore == null)
            {
                ErrorLogUtility.LogError("GetKeystore() returned a null value.", "Keystore.DeleteKeystore()");
            }
            else
            {
                keystore.DeleteManySafe(x => x.Address == address);
            }
        }
        #endregion

        #region Generate Keystore Addresses

        public static async Task GenerateKeystoreAddresses(bool convertCurrentAddr = true)
        {
            List<Keystore> keystoreList = new List<Keystore>();
            var converted = new List<(Account Account, string Sealed)>();

            var accounts = AccountData.GetAccounts();
            var accountList = accounts.FindAll().ToList();
            var amount = 1000;
            var progress = 0.00M;
            //Create 1000 keystore addresses
            await AnsiConsole.Progress()
                .StartAsync(async ctx =>
                {
                    var task1 = ctx.AddTask("[green]Generating Encrypted Keystore[/]");
                    var task2 = ctx.AddTask("[green]Encrypting Current Keys[/]");
                       
                    while (!ctx.IsFinished)
                    {
                        for (var i = 0; i < amount; i++)
                        {
                            //generating addresses, then encrypt private key and save to account db
                            var account = AccountData.CreateNewAccount(true);
                            var keystore = await WalletEncryptionService.EncryptWallet(account);
                            if (keystore != null)
                            {
                                keystoreList.Add(keystore);
                                progress += 0.1M;
                                task1.Increment(0.1);
                            }
                        }
                        task1.Increment(100);

                        if (convertCurrentAddr)
                        {
                            var accountListCount = accountList.Count();
                            double incr = 100 / accountListCount;
                            //Update current accounts to have private keys encrypted.
                            foreach (var account in accountList)
                            {
                                var keystore = await WalletEncryptionService.EncryptWallet(account);
                                if (keystore != null)
                                {
                                    keystore.IsUsed = true;
                                    keystoreList.Add(keystore);
                                    converted.Add((account, keystore.PrivateKey));
                                    task2.Increment(incr);
                                }
                            }
                            task2.Increment(100);
                        }
                        else
                        {
                            task2.Increment(100);
                        }
                    }
                });

            // The records that open the keys first, on disk, and only then the accounts' keys in their sealed form: a key whose
            // record is missing is lost. A record an earlier try left opens nothing (that try sealed no account), and would be
            // found in place of the new one.
            KeyRows.Save(DbContext.DB_Keystore, () =>
            {
                var records = DbContext.DB_Keystore.GetCollection<Keystore>(DbContext.RSRV_KEYSTORE);
                foreach (var (account, _) in converted) records.DeleteMany(x => x.Address == account.Address);
                records.InsertBulk(keystoreList);
            });
            foreach (var (account, sealedKey) in converted) account.PrivateKey = sealedKey;
            accounts.Update(converted.Select(x => x.Account));      // one transaction: all are sealed, or none
        }

        #endregion
    }
}
