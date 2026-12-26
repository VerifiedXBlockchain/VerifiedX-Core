using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Models.SmartContracts;
using VerifiedXCore.Utilities;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace VerifiedXCore.Bitcoin.Models
{
    public class TokenizedBitcoin
    {
        #region Variables
        public long Id { get; set; }
        public string SmartContractUID { get; set; }
        public string RBXAddress { get; set; }
        public string? DepositAddress { get; set; }
        public decimal Balance { get; set; }
        public decimal MyBalance { get { return GetMyBalance(RBXAddress, SmartContractUID); } }
        public string TokenName { get; set; }
        public string TokenDescription { get; set; }
        public long SmartContractMainId { get; set; }
        public bool IsPublished { get; set; }
        public bool TokenHasBecomeInsolvent { get; set; }

        #endregion

        public static LiteDB.ILiteCollection<TokenizedBitcoin> GetDb()
        {
            var db = DbContext.DB_Assets.GetCollection<TokenizedBitcoin>(DbContext.RSRV_BITCOIN_TOKENS);
            return db;
        }

        public static TokenizedBitcoin? GetTokenContract(string smartContractUID)
        {
            var scs = GetDb();
            if (scs != null)
            {
                var sc = scs.FindOne(x => x.SmartContractUID == smartContractUID);
                if (sc != null)
                {
                    return sc;
                }
            }

            return null;
        }
        public static async Task UpdateBalance(string address, decimal balance, string vfxAddress)
        {
            var scs = GetDb();
            if (scs != null)
            {
                if(vfxAddress == "NA")
                {
                    var sc = scs.FindOne(x => x.DepositAddress == address);
                    if (sc != null)
                    {
                        sc.Balance = balance;
                        scs.UpdateSafe(sc);
                    }
                }
                else
                {
                    var sc = scs.FindOne(x => x.DepositAddress == address && x.RBXAddress == vfxAddress);
                    if (sc != null)
                    {
                        sc.Balance = balance;
                        scs.UpdateSafe(sc);
                    }
                }
                
            }
        }

        /// <summary>Records whether the vault at this deposit address is insolvent (its vBTC in state exceeds its Bitcoin).</summary>
        public static async Task SetInsolvent(string address, bool insolvent)
        {
            var scs = GetDb();
            if (scs != null)
            {
                var sc = scs.FindOne(x => x.DepositAddress == address);
                if (sc != null && sc.TokenHasBecomeInsolvent != insolvent)
                {
                    sc.TokenHasBecomeInsolvent = insolvent;
                    scs.UpdateSafe(sc);
                }
            }
        }

        public static async Task<List<TokenizedBitcoin>> GetTokenPublishedNoAddressList()
        {
            List<TokenizedBitcoin> tokenList = new List<TokenizedBitcoin>();
            var scs = GetDb();
            if (scs != null)
            {
                tokenList = scs.Find(x => x.IsPublished && x.DepositAddress == null).ToList();
                if (tokenList.Any())
                {
                    return tokenList;
                }
            }

            return tokenList;
        }

        public static async Task<List<TokenizedBitcoin>?> GetTokenPublishedList()
        {
            var scs = GetDb();
            if (scs != null)
            {
                var sc = scs.Find(x => x.IsPublished).ToList();
                if (sc.Any())
                {
                    return sc;
                }
            }

            return null;
        }

        public static async Task<List<TokenizedBitcoin>?> GetTokenNotPublishedList()
        {
            var scs = GetDb();
            if (scs != null)
            {
                var sc = scs.Find(x => !x.IsPublished).ToList();
                if (sc.Any())
                {
                    return sc;
                }
            }

            return null;
        }

        /// <summary>Read one record per address and leave the store before checking its balance.</summary>
        internal static IEnumerable<TokenizedBitcoin> Deposits(LiteDB.ILiteCollection<TokenizedBitcoin> records)
        {
            foreach (var id in WalletRecordPage.ScanIds(records))
            {
                var record = records.FindById(id);
                if (record?.DepositAddress is not { Length: <= 128 }) continue;
                yield return new TokenizedBitcoin
                {
                    Id = id, SmartContractUID = record.SmartContractUID, RBXAddress = VBTCContractV2.RecordedText(record.RBXAddress),
                    DepositAddress = record.DepositAddress, Balance = record.Balance
                };
            }
        }

        /// <summary>One page for the V1 list. Keep its existing Task result on the wire.</summary>
        internal static Task<List<TokenizedBitcoin>?> GetTokenizedList(long after, out long? next)
        {
            var records = GetDb();
            var rows = new List<TokenizedBitcoin>();
            foreach (var id in WalletRecordPage.Ids(records, after, out next))
            {
                var record = records.FindById(id);
                if (record == null) continue;
                record.DepositAddress = VBTCContractV2.RecordedText(record.DepositAddress);
                record.RBXAddress = VBTCContractV2.RecordedText(record.RBXAddress);
                record.TokenName = Cut(record.TokenName);
                record.TokenDescription = Cut(record.TokenDescription);
                rows.Add(record);
            }
            return Task.FromResult(rows.Count == 0 ? null : rows);
        }

        public static async Task<TokenizedBitcoin?> GetTokenizedBitcoin(string scUID)
        {
            var scs = GetDb();
            if (scs != null)
            {
                var sc = scs.FindOne(x => x.SmartContractUID == scUID);
                if (sc != null)
                {
                    return sc;
                }
            }

            return null;
        }

        /// <summary>The most characters of a token's name, and of its description, a record keeps (as a copy kept without texts does).</summary>
        internal const int MaxRecordedNameChars = 128;

        /// <summary>
        /// A V1 record of a contract, every text with a bound: an address longer than any address can be
        /// (VBTCContractV2.MaxRecordedText) is not kept, and the name and description are cut to
        /// <see cref="MaxRecordedNameChars"/>. A V1 contract's code can compute any of them.
        /// </summary>
        internal static TokenizedBitcoin NewRecord(SmartContractMain scMain, TokenizationFeature tknz, string? vfxAddress) => new TokenizedBitcoin
        {
            DepositAddress = VBTCContractV2.RecordedText(tknz.DepositAddress),
            IsPublished = false,
            RBXAddress = VBTCContractV2.RecordedText(vfxAddress ?? scMain.MinterAddress),
            SmartContractMainId = scMain.Id,
            SmartContractUID = scMain.SmartContractUID,
            TokenDescription = Cut(scMain.Description),
            TokenName = Cut(scMain.Name),
        };

        private static string? Cut(string? text) => text == null ? null : TokenAccount.Cut(text, MaxRecordedNameChars);

        /// <summary>Whether a record's texts are already in the form <see cref="NewRecord"/> gives them.</summary>
        internal static bool IsBounded(TokenizedBitcoin record) =>
            VBTCContractV2.RecordedText(record.DepositAddress) == record.DepositAddress && VBTCContractV2.RecordedText(record.RBXAddress) == record.RBXAddress
            && Cut(record.TokenName) == record.TokenName && Cut(record.TokenDescription) == record.TokenDescription;

        /// <summary>
        /// Brings the record under the store id <paramref name="id"/>, written by an earlier build, to <see cref="NewRecord"/>'s form
        /// (the start pass, once). Only its four texts are written, which nothing changes after a record's insert; its balance,
        /// solvency and published flag, which other work writes meanwhile, are left as the store has them. The write holds only
        /// where a text is still over its bound.
        /// </summary>
        internal static void KeepBounded(long id)
        {
            try
            {
                var scs = GetDb();
                if (scs.FindById(id) is not { } record || IsBounded(record)) return;
                var deposit = VBTCContractV2.RecordedText(record.DepositAddress);
                var holder = VBTCContractV2.RecordedText(record.RBXAddress);
                var name = Cut(record.TokenName);
                var description = Cut(record.TokenDescription);
                const int most = VBTCContractV2.MaxRecordedText;
                const int nameMost = MaxRecordedNameChars;
                UpdateFields(scs, x => new TokenizedBitcoin { DepositAddress = deposit, RBXAddress = holder!, TokenName = name!, TokenDescription = description! },
                    x => x.Id == id && ((x.DepositAddress != null && x.DepositAddress.Length > most) || (x.RBXAddress != null && x.RBXAddress.Length > most)
                        || (x.TokenName != null && x.TokenName.Length > nameMost) || (x.TokenDescription != null && x.TokenDescription.Length > nameMost)));
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError(ex.ToString(), "TokenizedBitcoin.KeepBounded()");
            }
        }

        /// <summary>The one partial update of records: the fields <paramref name="set"/> names, where <paramref name="where"/> holds as the store writes.</summary>
        private static int UpdateFields(LiteDB.ILiteCollection<TokenizedBitcoin> scs, System.Linq.Expressions.Expression<Func<TokenizedBitcoin, TokenizedBitcoin>> set,
            System.Linq.Expressions.Expression<Func<TokenizedBitcoin, bool>> where) => scs.UpdateManySafe(set, where);

        public static async Task SaveSmartContract(SmartContractMain scMain, string? scText = null, string? vfxAddress = null)
        {
            var scs = GetDb();

            var exist = scs.FindOne(x => x.SmartContractUID == scMain.SmartContractUID);

            if (exist == null)
            {
                if(scMain.Features != null)
                {
                    var tknzFeature = scMain.Features.Where(x => x.FeatureName == FeatureName.Tokenization).Select(x => x.FeatureFeatures).FirstOrDefault();
                    if (tknzFeature != null)
                    {
                        var tknz = (TokenizationFeature)tknzFeature;
                        if(tknz != null)
                        {
                            scs.InsertSafe(NewRecord(scMain, tknz, vfxAddress));
                        }
                        else
                        {
                            SCLogUtility.Log("Failed to read tokenization feature, but it was found", "TokenizedBitcoin.SaveSmartContract()");
                        }
                    }
                    else
                    {
                        SCLogUtility.Log("No tokenization features found on SC", "TokenizedBitcoin.SaveSmartContract()");
                    }
                }
                else
                {
                    SCLogUtility.Log("No features found on SC", "TokenizedBitcoin.SaveSmartContract()");
                }
            }
            if (scText != null)
            {
                SaveSCLocaly(scMain, scText);
            }

        }
        public static async Task SaveSmartContractCoinTransfer(SmartContractMain scMain, string vfxAddress, string? scText = null)
        {
            var scs = GetDb();

            var exist = scs.FindOne(x => x.SmartContractUID == scMain.SmartContractUID && x.RBXAddress == vfxAddress);

            if (exist == null)
            {
                if (scMain.Features != null)
                {
                    var tknzFeature = scMain.Features.Where(x => x.FeatureName == FeatureName.Tokenization).Select(x => x.FeatureFeatures).FirstOrDefault();
                    if (tknzFeature != null)
                    {
                        var tknz = (TokenizationFeature)tknzFeature;
                        if (tknz != null)
                        {
                            scs.InsertSafe(NewRecord(scMain, tknz, vfxAddress));
                        }
                        else
                        {
                            SCLogUtility.Log("Failed to read tokenization feature, but it was found", "TokenizedBitcoin.SaveSmartContract()");
                        }
                    }
                    else
                    {
                        SCLogUtility.Log("No tokenization features found on SC", "TokenizedBitcoin.SaveSmartContract()");
                    }
                }
                else
                {
                    SCLogUtility.Log("No features found on SC", "TokenizedBitcoin.SaveSmartContract()");
                }
            }
            if (scText != null)
            {
                SaveSCLocaly(scMain, scText);
            }

        }
        /// <summary>
        /// Whether this wallet still makes a V1 record for a contract it receives or restores: not from Globals.VbtcV1RetirementHeight
        /// (V1 vBTC is retired; a record would only hold a received contract's texts outside every bound). Records the wallet
        /// already has stay.
        /// </summary>
        public static bool RecordsReceivedContracts => (Globals.LastBlock?.Height ?? 0) + 1 < Globals.VbtcV1RetirementHeight;

        public static void DeleteSmartContract(string scUID) => DeleteRecords(x => x.SmartContractUID == scUID);

        /// <summary>The records under the store ids <paramref name="ids"/> (the start pass's removal of ids no contract can have).</summary>
        public static void DeleteRecordsById(IEnumerable<long> ids) { foreach (var id in ids) DeleteRecords(x => x.Id == id); }

        private static void DeleteRecords(System.Linq.Expressions.Expression<Func<TokenizedBitcoin, bool>> which)
        {
            try
            {
                var scs = GetDb();

                scs.DeleteManySafe(which);
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError(ex.ToString(), "TokenizedBitcoin.DeleteSmartContract()");
            }
        }
        public static async Task SetTokenContractIsPublished(string scUID)
        {
            var scs = GetDb();

            var scMain = GetTokenContract(scUID);

            if (scMain != null)
            {
                var recordId = scMain.Id;
                UpdateFields(scs, x => new TokenizedBitcoin { IsPublished = true }, x => x.Id == recordId); // its flag only
            }
        }

        public static void SaveSCLocaly(SmartContractMain scMain, string scText) => VerifiedXCore.Utilities.SafeTask.Forget(SaveSCLocalyAsync(scMain, scText), "TokenizedBitcoin.SaveSCLocaly");

        private static async Task SaveSCLocalyAsync(SmartContractMain scMain, string scText)
        {
            try
            {
                string MainFolder = Globals.IsTestNet != true ? "RBX" : "RBXTest";
                var databaseLocation = Globals.IsTestNet != true ? "SmartContracts" : "SmartContractsTestNet";
                var text = scText;
                string path = "";
                if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
                {
                    string homeDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                    path = homeDirectory + Path.DirectorySeparatorChar + "rbx" + Path.DirectorySeparatorChar + databaseLocation + Path.DirectorySeparatorChar;
                }
                else
                {
                    if (Debugger.IsAttached)
                    {
                        path = Directory.GetCurrentDirectory() + Path.DirectorySeparatorChar + "DBs" + Path.DirectorySeparatorChar + databaseLocation + Path.DirectorySeparatorChar;
                    }
                    else
                    {
                        path = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) + Path.DirectorySeparatorChar + MainFolder + Path.DirectorySeparatorChar + databaseLocation + Path.DirectorySeparatorChar;
                    }
                }
                // The UID comes from the contract source (a caller's request or a block), and it names this file.
                var scName = (scMain.SmartContractUID ?? "").Split(':');
                if (!VerifiedXCore.Utilities.NFTAssetFileUtility.IsSafeScUidFolder(scName[0]))
                {
                    SCLogUtility.Log($"Refused to save the source of a contract whose UID is not a file name: {scMain.SmartContractUID}", "TokenizedBitcoin.SaveSCLocaly()");
                    return;
                }

                if (!Directory.Exists(path))
                {
                    Directory.CreateDirectory(path);
                }

                await File.AppendAllTextAsync(path + scName[0].ToString() + ".trlm", text);
            }
            catch (Exception ex)
            {
                SCLogUtility.Log($"Failed to save smart contract locally: {scMain.SmartContractUID}. Error Message: {ex.ToString()}",
                "TokenizedBitcoin.SaveSCLocally(SmartContractMain scMain, string scText)");
            }
        }

        private decimal GetMyBalance(string vfxAddress, string scUID)
        {
            var scStateTreiRec = SmartContractStateTrei.GetSmartContractState(scUID);

            if (scStateTreiRec == null)
                return 0.0M;

            var balances = VerifiedXCore.Bitcoin.Attestation.VaultLedgerStore.HasLedger(scStateTreiRec) ? VerifiedXCore.Bitcoin.Attestation.VaultLedgerStore.Rows(scStateTreiRec).Where(x => x.FromAddress == vfxAddress || x.ToAddress == vfxAddress).ToList() : null;

            if (scStateTreiRec.OwnerAddress == vfxAddress)
            {
                if(balances != null)
                {
                    var balance = balances.Sum(x => x.Amount);
                    var finalBalance = Balance + balance;

                    return finalBalance;
                }

                return Balance;
            }
            else
            {
                if(balances != null)
                {
                    var balance = balances.Sum(x => x.Amount);
                    return balance;
                }

                return 0.0M;
            }
        }
    }
}
