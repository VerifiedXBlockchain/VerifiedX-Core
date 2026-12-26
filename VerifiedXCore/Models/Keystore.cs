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
            var accounts = AccountData.GetAccounts();
            if(keystores != null && accounts != null)
            {
                while (keystores.FindOne(x => x.IsUsed == false) is { } keystore)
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

                    // Given out before, by a call that could not mark it: the next one is taken.
                    keystore.IsUsed = true;
                    KeyRows.SaveChange(DbContext.DB_Keystore, () => keystores.Update(keystore));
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

        /// <summary>
        /// Whether a stored account's key is sealed. A second encryption would seal the sealed key, and a record that opens one
        /// must stay: without it the key is lost.
        /// </summary>
        public static bool AnyAccountSealed() =>
            AccountData.GetAccounts().FindAll().Any(x => !string.IsNullOrEmpty(x.PrivateKey) && !WalletEncryptionService.IsPlainKey(x.PrivateKey))
            || Bitcoin.Models.BitcoinAccount.GetBitcoin()?.FindAll().Any(x => x.IsEncrypted) == true;

        /// <summary>
        /// Makes 1,000 new keys, sealed under this password, and with <paramref name="convertCurrentAddr"/> seals the
        /// accounts' own (WalletEncryptionService.EncryptAll, which has seen that none is sealed yet). Throws, with nothing written,
        /// when one of the keys was not sealed. Throws when the records or
        /// the sealed accounts are not known to be on disk; the accounts may be sealed all the same then. When it is the records,
        /// none is: this try's records go again, or the next start would take the wallet for an encrypted one.
        /// </summary>
        public static async Task GenerateKeystoreAddresses(string password, bool convertCurrentAddr = true)
        {
            async Task<Keystore> Seal(Account account) => await WalletEncryptionService.EncryptWallet(account, password)
                ?? throw new KeyNotSavedException($"the key of {account.Address} was not sealed.");

            List<Keystore> keystoreList = new List<Keystore>();
            var converted = new List<(long Id, string Sealed)>();

            var accounts = AccountData.GetAccounts();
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
                            keystoreList.Add(await Seal(account));
                            progress += 0.1M;
                            task1.Increment(0.1);
                        }
                        task1.Increment(100);

                        if (convertCurrentAddr)
                        {
                            // Read only now: the new keys took seconds, and an account may have come meanwhile.
                            var accountList = accounts.FindAll().ToList();
                            var accountListCount = accountList.Count();
                            double incr = 100 / accountListCount;
                            //Update current accounts to have private keys encrypted.
                            foreach (var account in accountList)
                            {
                                var keystore = await Seal(account);
                                keystore.IsUsed = true;
                                keystoreList.Add(keystore);
                                converted.Add((account.Id, keystore.PrivateKey));
                                task2.Increment(incr);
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
            // record is missing is lost. The stores do not close between the two.
            using var unit = DbBackgroundWork.Enter();
            if (!unit.Entered) throw new KeyNotSavedException("the node is closing.");
            var records = DbContext.DB_Keystore.GetCollection<Keystore>(DbContext.RSRV_KEYSTORE);
            KeyRows.SaveInside(DbContext.DB_Keystore, () =>
            {
                if (!convertCurrentAddr) { records.InsertBulk(keystoreList); return; }
                // No account is sealed yet, so the records an earlier try left open nothing. They are sealed under that try's
                // password: its new keys would be given out as this one's, and the right password be refused. All go, with the new
                // ones in one transaction.
                DbContext.DB_Keystore.BeginTrans();
                try
                {
                    records.DeleteAll();
                    records.InsertBulk(keystoreList);
                    DbContext.DB_Keystore.Commit();
                }
                catch { DbContext.DB_Keystore.Rollback(); throw; }
            }, undo: !convertCurrentAddr ? null : () => { if (!AnyAccountSealed()) records.DeleteAll(); });      // all are this try's
            if (!convertCurrentAddr) return;
            // The key alone: what else is in the row, a balance for one, may have changed since it was read. One transaction: all
            // are sealed, or none.
            var sealedOnce = false;
            void SealAccounts()
            {
                DbContext.DB_Wallet.BeginTrans();
                try
                {
                    foreach (var (id, sealedKey) in converted) accounts.UpdateMany(x => new Account { PrivateKey = sealedKey }, x => x.Id == id);
                    DbContext.DB_Wallet.Commit();
                    sealedOnce = true;
                }
                catch { DbContext.DB_Wallet.Rollback(); throw; }
            }
            KeyNotSavedException? notOnDisk = null;
            try { KeyRows.SaveInside(DbContext.DB_Wallet, SealAccounts); }
            catch (KeyNotSavedException ex) when (sealedOnce) { notOnDisk = ex; }      // told below: the time it took was time for such a change
            // One that had read its row before and wrote it back after has put the plain key there again.
            if (accounts.FindAll().Any(x => WalletEncryptionService.IsPlainKey(x.PrivateKey))) KeyRows.SaveInside(DbContext.DB_Wallet, SealAccounts);
            if (notOnDisk != null) throw notOnDisk;
        }

        #endregion
    }
}
