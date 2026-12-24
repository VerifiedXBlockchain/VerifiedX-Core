using VerifiedXCore.Extensions;
using VerifiedXCore.Data;
using VerifiedXCore.Services;
using VerifiedXCore.Trillium;
using VerifiedXCore.Utilities;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Newtonsoft.Json;

namespace VerifiedXCore.Models.SmartContracts
{
    public class SmartContractMain
    {
        public long Id { get; set; }
        public string Name { get; set; } //User Defined
        public string Description { get; set; } //User Defined
        public string MinterAddress { get; set; } //User Defined
        public string MinterName { get; set; } //User Defined
        public SmartContractAsset SmartContractAsset { get; set; }
        public bool IsPublic { get; set; } //System Set
        public string SmartContractUID { get; set; }//System Set
        public bool IsMinter { get; set; }
        public bool IsPublished { get; set; }
        public bool IsToken { get; set; }
        public int? SCVersion { get; set; }
        public bool IsLocked { get { return SmartContractData.GetSmartContractLockState(SmartContractUID); } }
        public string? NextOwner { get { return SmartContractData.GetSmartContractNextOwner(SmartContractUID); } }
        public Dictionary<string, string>? Properties { get; set; }
        public List<SmartContractFeatures>? Features { get; set; }

        public class SmartContractData
        {
            public static LiteDB.ILiteCollection<SmartContractMain> GetSCs()
            {
                var scs = DbContext.DB_Assets.GetCollection<SmartContractMain>(DbContext.RSRV_ASSETS);
                return scs;
            }
            public static List<SmartContractMain>? GetSmartContractList()
            {
                var scs = GetSCs();
                if (scs != null)
                {
                    var sc = scs.FindAll().ToList();
                    if (sc != null)
                    {
                        return sc;
                    }
                }

                return null;
            }

            /// <summary>
            /// A summary of each copy that <paramref name="keep"/> takes (all when null), read one copy at a time: what the list
            /// routes and the start pass look at, without every copy's texts held at once, which could be more memory than the
            /// node has. See <see cref="Summary"/>.
            /// </summary>
            public static List<SmartContractMain> GetCopySummaries(Func<SmartContractMain, bool>? keep = null) =>
                GetSCs().FindAll().Where(sc => keep == null || keep(sc)).Select(Summary).ToList();

            /// <summary>A copy's record id, id, flags and the names of its features, without their texts.</summary>
            public static SmartContractMain Summary(SmartContractMain sc) => new SmartContractMain
            {
                Id = sc.Id,
                SmartContractUID = sc.SmartContractUID,
                IsMinter = sc.IsMinter,
                IsPublished = sc.IsPublished,
                IsToken = sc.IsToken,
                Features = sc.Features?.Where(f => f != null).Select(f => new SmartContractFeatures { FeatureName = f.FeatureName }).ToList(),
            };

            public static SmartContractMain? GetSmartContract(string smartContractUID)
            {
                var scs = GetSCs();
                if(scs != null)
                {
                    var sc = scs.FindOne(x => x.SmartContractUID == smartContractUID);
                    if(sc != null)
                    {
                        return sc;
                    }
                }

                return null;
            }
            public static void SetSmartContractIsPublished(string scUID)
            {
                var scs = GetSCs();

                var scMain = GetSmartContract(scUID);

                if(scMain != null)
                {
                    scMain.IsPublished = true;
                    SCLogUtility.Log($"Smart Contract Has Been Minted to Network : {scMain.SmartContractUID}", "SmartContractMain.SetSmartContractIsPublished(string scUID)");
                    scs.UpdateSafe(scMain);
                }              
            }

            public static bool GetSmartContractLockState(string scUID)
            {
                try
                {
                    int count = 0;
                    bool exit = false;
                    while(Globals.TreisUpdating && !exit)
                    {
                        count += 1;
                        Thread.Sleep(500);

                        if (count >= 10)
                            exit = true;
                    }
                    var scStateTreiRec = SmartContractStateTrei.GetSmartContractState(scUID);
                    if (scStateTreiRec == null)
                        return false;

                    if (scStateTreiRec.IsLocked)
                        return true;
                }
                catch { }
                
                return false;
            }

            public static string? GetSmartContractNextOwner(string scUID)
            {
                try
                {
                    int count = 0;
                    bool exit = false;
                    while (Globals.TreisUpdating && !exit)
                    {
                        count += 1;
                        Thread.Sleep(500);

                        if (count >= 10)
                            exit = true;
                    }
                    var scStateTreiRec = SmartContractStateTrei.GetSmartContractState(scUID);
                    if (scStateTreiRec == null)
                        return null;

                    if (scStateTreiRec.NextOwner == null)
                        return null;

                    return scStateTreiRec.NextOwner;
                }
                catch { }

                return null;
            }
            /// <returns>Whether the store holds the copy: false when it was not there and the insert failed (InsertSafe gives no id
            /// and logs it).</returns>
            public static bool SaveSmartContract(SmartContractMain scMain, string? scText)
            {
                var scs = GetSCs();

                var exist = scs.FindOne(x => x.SmartContractUID == scMain.SmartContractUID);

                if (exist == null)
                {
                    var inserted = scs.InsertSafe(scMain);
                    if (inserted == null || inserted.IsNull) return false;
                    // The source beside a new copy only: one already there keeps its own.
                    if (scText != null) SaveSCLocaly(scMain, scText);
                }
                return true;
            }

            /// <summary>
            /// The least a wallet's copy of a contract read from code the chain holds may take as stored, in bytes, whatever the
            /// size of that code: a few times what the texts of an ordinary NFT take. See <see cref="ReadCopyLimit"/>.
            /// </summary>
            public const int MaxReadCopyBytes = 16 * 1024;

            /// <summary>
            /// The bytes a copy may take for each character of the code it was read from, past <see cref="MaxReadCopyBytes"/>.
            /// Code the node writes holds its texts as they are, but packed code holds a text repeated in each evolve state in a
            /// few characters: each 258 bytes repeated cost the packing two or three, about 40 bytes of copy for each character
            /// of code at the most (25 states sharing a 5,000-character text take 17). Code that computes its texts takes far
            /// more, and that is what this bounds: a copy grows with the fee its code paid.
            /// </summary>
            public const int ReadCopyBytesPerCodeChar = 64;

            /// <summary>
            /// The most a copy read from <paramref name="code"/> may take as stored: <see cref="MaxReadCopyBytes"/>, or
            /// <see cref="ReadCopyBytesPerCodeChar"/> for each character of the code when that is more. What a copy takes grows
            /// with what the code took to send, not with what it computes.
            /// </summary>
            public static long ReadCopyLimit(string? code) => Math.Max(MaxReadCopyBytes, (long)ReadCopyBytesPerCodeChar * (code?.Length ?? 0));

            /// <summary>The longest a text of a vault's copy is kept when the whole copy is past its limit (<see cref="FitReadCopy"/>).</summary>
            public const int VaultCopyTextChars = 1_024;

            /// <summary>
            /// Fits a copy read from <paramref name="code"/>, which the chain holds under <paramref name="chainUid"/>, within
            /// <see cref="ReadCopyLimit"/>, or says why it is not kept. A copy past the limit is not kept, unless the chain reads
            /// the contract as a vault: the wallet's vault routes need its copy, so its texts that no vault rule reads (names,
            /// description, properties, asset fields; not its key, address, ceremony proof or validators) are cut to
            /// <see cref="VaultCopyTextChars"/>, and it is kept if that fits. Code the node writes holds its texts as they are
            /// and never needs the cut; a vault whose code computes them could not be transferred from its copy anyway (a
            /// vault's transfer carries its stored code exactly).
            /// </summary>
            internal static string? FitReadCopy(SmartContractMain copy, string chainUid, string? code)
            {
                long stored;
                try { stored = StoredLength(copy); }
                catch (Exception ex) { return $"its size could not be measured: {ex.Message}"; }
                var limit = ReadCopyLimit(code);
                if (stored <= limit) return null;
                if (VerifiedXCore.Bitcoin.Services.VBTCService.ChainVaultForRecord(chainUid) == null)
                    return $"it takes {stored} bytes, more than the {limit} a copy of this contract's code may take";
                CutVaultCopyTexts(copy);
                try { stored = StoredLength(copy); }
                catch (Exception ex) { return $"its size could not be measured: {ex.Message}"; }
                return stored <= limit ? null : $"it takes {stored} bytes with its texts cut, more than the {limit} a copy of this vault's code may take";
            }

            private static string? Cut(string? text) => text != null && text.Length > VaultCopyTextChars ? text[..VaultCopyTextChars] : text;

            private static void CutVaultCopyTexts(SmartContractMain copy)
            {
                copy.Name = Cut(copy.Name)!;
                copy.Description = Cut(copy.Description)!;
                copy.MinterName = Cut(copy.MinterName)!;
                copy.MinterAddress = Cut(copy.MinterAddress)!;
                if (copy.Properties != null)
                    copy.Properties = copy.Properties.Take(16).ToDictionary(p => Cut(p.Key)!, p => Cut(p.Value)!);
                if (copy.SmartContractAsset is { } asset)
                {
                    asset.Name = Cut(asset.Name)!;
                    asset.Location = Cut(asset.Location)!;
                    asset.AssetAuthorName = Cut(asset.AssetAuthorName)!;
                    asset.Extension = Cut(asset.Extension)!;
                }
                foreach (var feature in copy.Features ?? new List<SmartContractFeatures>())
                {
                    if (feature?.FeatureFeatures is TokenizationV2Feature vault)
                    {
                        vault.AssetName = Cut(vault.AssetName)!;
                        vault.AssetTicker = Cut(vault.AssetTicker)!;
                        vault.ImageBase = Cut(vault.ImageBase)!;
                    }
                }
            }

            /// <summary>
            /// Contracts whose copy was not kept, by id and the digest of their code: a catch-up or restore does not read them again
            /// until the code under the id changes. Lost at a restart, so the first catch-up after one reads each once.
            /// </summary>
            private static readonly VerifiedXCore.Utilities.TwoGenerationCache<string, bool> RefusedCopies = new(4_096, StringComparer.Ordinal);

            private static string RefusedKey(string chainUid, string? code) => chainUid + "|" + VerifiedXCore.Services.LedgerIntegrityRules.BodyDigest(code ?? "");

            /// <summary>Whether a copy of <paramref name="code"/> under <paramref name="chainUid"/> was refused here already (see <see cref="FitReadCopy"/>).</summary>
            public static bool CopyRefused(string chainUid, string? code) => RefusedCopies.TryGet(RefusedKey(chainUid, code), out _);

            internal static void NoteRefused(string chainUid, string? code) => RefusedCopies.Set(RefusedKey(chainUid, code), true);

            /// <summary>Tests only: forgets the copies refused.</summary>
            internal static void ForgetRefusedCopies() => RefusedCopies.Clear();

            /// <summary>
            /// What the texts of a copy take as the store writes them. The copy's own fields that read the state (IsLocked,
            /// NextOwner) are left out: they are not texts of the code.
            /// </summary>
            internal static long StoredLength(SmartContractMain copy)
            {
                var mapper = LiteDB.BsonMapper.Global;
                var texts = new LiteDB.BsonDocument
                {
                    [nameof(Name)] = copy.Name,
                    [nameof(Description)] = copy.Description,
                    [nameof(MinterAddress)] = copy.MinterAddress,
                    [nameof(MinterName)] = copy.MinterName,
                    [nameof(SmartContractUID)] = copy.SmartContractUID,
                    [nameof(SmartContractAsset)] = mapper.Serialize(typeof(SmartContractAsset), copy.SmartContractAsset),
                    [nameof(Properties)] = mapper.Serialize(typeof(Dictionary<string, string>), copy.Properties),
                    [nameof(Features)] = mapper.Serialize(typeof(List<SmartContractFeatures>), copy.Features),
                };
                return LiteDB.BsonSerializer.Serialize(texts).LongLength;
            }

            /// <summary>
            /// Keeps the wallet's copy of the contract the chain holds under <paramref name="chainUid"/>, read from its code: under
            /// that id, whatever id the code gives (code that reads the clock can give another at each read, and a copy under one
            /// of those would never be found again), and only within <see cref="ReadCopyLimit"/> of <paramref name="code"/>, the
            /// code it was read from (<see cref="FitReadCopy"/>). False when it is not kept; a copy already there under the id
            /// stays as it is.
            /// </summary>
            public static bool SaveReadCopy(SmartContractMain scMain, string chainUid, string? code, string? scText = null)
            {
                scMain.SmartContractUID = chainUid;
                if (FitReadCopy(scMain, chainUid, code) is { } why)
                {
                    NoteRefused(chainUid, code);
                    SCLogUtility.Log($"The wallet keeps no copy of contract {chainUid}: {why}.", "SmartContractMain.SaveReadCopy()");
                    return false;
                }
                // True only for a copy the store holds.
                if (SaveSmartContract(scMain, scText)) return true;
                ErrorLogUtility.LogError($"The wallet's copy of contract {chainUid} was not written.", "SmartContractMain.SaveReadCopy()");
                return false;
            }

            public static void UpdateSmartContract(SmartContractMain scMain)
            {
                var scs = GetSCs();

                scs.UpdateSafe(scMain);
            }

            public static void DeleteSmartContract(string scUID)
            {
                try
                {
                    var scs = GetSCs();

                    scs.DeleteManySafe(x => x.SmartContractUID == scUID);
                    // Its source goes with it: a contract sent back and forth would otherwise leave one for each time it came.
                    if (LocalSourcePath(scUID) is { } source && File.Exists(source)) File.Delete(source);
                }
                catch(Exception ex)
                {                    
                    ErrorLogUtility.LogError(ex.ToString(), "SmartContractMain.DeleteSmartContract()");
                }
            }
            public static void SaveSCLocaly(SmartContractMain scMain, string scText) => VerifiedXCore.Utilities.SafeTask.Forget(SaveSCLocalyAsync(scMain, scText), "SmartContractData.SaveSCLocaly");

            /// <summary>
            /// Where the source of the copy kept under <paramref name="scUID"/> is written: beside the node's databases when it runs
            /// from a folder of its own (Globals.CustomPath), as every other store of the node is (GetPathUtility). Null for an id
            /// that is not a file name.
            /// </summary>
            internal static string? LocalSourcePath(string? scUID)
            {
                string MainFolder = Globals.IsTestNet != true ? "RBX" : "RBXTest";
                var databaseLocation = Globals.IsTestNet != true ? "SmartContracts" : "SmartContractsTestNet";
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
                if (!string.IsNullOrEmpty(Globals.CustomPath))
                    path = Globals.CustomPath + MainFolder + Path.DirectorySeparatorChar + databaseLocation + Path.DirectorySeparatorChar;
                // The UID comes from the contract source (a caller's request or a block), and it names this file.
                var scName = (scUID ?? "").Split(':');
                return VerifiedXCore.Utilities.NFTAssetFileUtility.IsSafeScUidFolder(scName[0]) ? path + scName[0] + ".trlm" : null;
            }

            private static async Task SaveSCLocalyAsync(SmartContractMain scMain, string scText)
            {
                try
                {
                    if (LocalSourcePath(scMain.SmartContractUID) is not { } file)
                    {
                        SCLogUtility.Log($"Refused to save the source of a contract whose UID is not a file name: {scMain.SmartContractUID}", "SmartContractMain.SaveSCLocaly()");
                        return;
                    }
                    Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                    // In place: one source for each contract, whatever came before.
                    await File.WriteAllTextAsync(file, scText);
                }
                catch (Exception ex)
                {
                    SCLogUtility.Log($"Failed to save smart contract locally: {scMain.SmartContractUID}. Error Message: {ex.ToString()}",
                    "SmartContractMain.SaveSCLocally(SmartContractMain scMain, string scText)");
                }
            }

            /// <summary>Tests only: runs with a body's text as <see cref="CreateSmartContract"/> is about to run it.</summary>
            internal static Action<string>? CreateForTests;

            // Runs on past the caller (block apply waits for it only so long): inside DbBackgroundWork, so closing the stores waits
            // for it. While a close is under way the contract is not saved.
            /// <remarks><paramref name="chainUid"/>: the id the chain holds the contract under, when the code is the chain's or a
            /// transaction's for it; the copy is then kept as <see cref="SaveReadCopy"/> keeps it.</remarks>
            public static void CreateSmartContract(string scText, bool alreadyDecoded = false, string? chainUid = null) => VerifiedXCore.Utilities.SafeTask.Forget(VerifiedXCore.Data.DbBackgroundWork.RunAsync(() => CreateSmartContractAsync(scText, alreadyDecoded, chainUid)), "SmartContractData.CreateSmartContract");

            /// <summary>
            /// As <see cref="CreateSmartContract"/> with the chain's id, for a caller that answers whether the copy was kept: true
            /// only when it was saved (or one was there already).
            /// </summary>
            public static async Task<bool> CreateReadCopyAsync(string scText, string chainUid)
            {
                var kept = false;
                var ran = await VerifiedXCore.Data.DbBackgroundWork.RunAsync(async () => kept = await CreateSmartContractAsync(scText, false, chainUid));
                return ran && kept;
            }

            /// <returns>Whether a copy was saved.</returns>
            private static async Task<bool> CreateSmartContractAsync(string scText, bool alreadyDecoded, string? chainUid)
            {
                try
                {
                    // The body may come from a block's transaction this node was sent: it is unpacked and read within the
                    // size and nesting limits of a new body before anything runs it.
                    if (VerifiedXCore.Services.LedgerIntegrityRules.ContractBodyReadRefusal(scText, alreadyDecoded, out var textFromByte) is { } refusal)
                    {
                        SCLogUtility.Log($"Refused to save a contract: {refusal}", "SmartContractMain.CreateSmartContractAsync()");
                        return false;
                    }
                    CreateForTests?.Invoke(textFromByte!);

                    if (textFromByte != null && textFromByte.TrimStart().StartsWith("#", StringComparison.Ordinal))
                        throw new InvalidOperationException("A contract body cannot be a console command.");

                    // Within one read's budget, as every other read of a stored body: a body can grow with the date, and past
                    // the budget it is not saved (its owner in the state is unchanged).
                    using var budget = VerifiedXCore.Trillium.ContractReadBudget.Begin();
                    budget.CallWorkPerRun = VerifiedXCore.Services.LedgerIntegrityRules.ContractCallWork(VerifiedXCore.Services.LedgerIntegrityRules.ParseContractBody(textFromByte!).Root).Work;

                    var repl = new TrilliumRepl();
                    repl.Run("#reset");
                    repl.Run(VerifiedXCore.Services.ContractClock.Prepare(textFromByte)); // in a block: the block's time, not this node's clock

                    var scUID = repl.Run(@"GetNFTId()").Value.ToString();
                    var features = repl.Run(@"GetNFTFeatures()").Value.ToString();

                    var minterName = repl.Run(@"MinterName").Value.ToString();
                    var name = repl.Run(@"Name").Value.ToString();
                    var description = repl.Run(@"Description").Value.ToString();
                    var minterAddress = repl.Run(@"MinterAddress").Value.ToString();
                    var fileSize = Convert.ToInt32(repl.Run(@"FileSize").Value.ToString());
                    var fileName = repl.Run(@"FileName").Value.ToString();
                    var assetAuthorName = repl.Run(@"AssetAuthorName").Value.ToString();

                    var scVersion = repl.Run(@"SCVersion").Value != null ? (int)repl.Run(@"SCVersion").Value : 0;
                    var properties = repl.Run(@"getProperties(Properties)").Value;

                    var mainData = repl.Run(@"NftMain(""nftdata"")").Value.ToString();
                    var mainDataArray = mainData.Split(new string[] { "|->" }, StringSplitOptions.None);

                    var assetData = repl.Run(@"NftMain(""getnftassetdata"")").Value.ToString();
                    var assetDataArray = assetData.Split(new string[] { "|->" }, StringSplitOptions.None);

                    var extension = !string.IsNullOrWhiteSpace(fileName) ? Path.GetExtension(fileName) : "";
                    var smartContractMain = GetSmartContractMain(name, description, minterAddress, minterName, scUID, features, scVersion);
                    if (properties != null)
                    {
                        smartContractMain.Properties = (Dictionary<string, string>)properties;
                    }
                    var smartContractAssset = SmartContractAsset.GetSmartContractAsset(assetAuthorName, fileName, "Asset Folder", extension, fileSize);
                    smartContractMain.SmartContractAsset = smartContractAssset;


                    if (!string.IsNullOrWhiteSpace((string)features))
                    {
                        List<SmartContractFeatures> featuresList = new List<SmartContractFeatures>();
                        var feats = (string)features;
                        if (feats.Contains(":"))
                        {
                            var featureList = feats.Split(':');
                            foreach (var feature in featureList)
                            {
                                SmartContractFeatures scFeature = new SmartContractFeatures();
                                var featureName = (FeatureName)Convert.ToInt32(feature);
                                switch (featureName)
                                {
                                    case FeatureName.Royalty:
                                        var royaltyData = repl.Run(@"NftMain(""getroyaltydata"")").Value.ToString();
                                        var royaltyArray = royaltyData.Split(new string[] { "|->" }, StringSplitOptions.None);
                                        var royaltyFeature = RoyaltyFeature.GetRoyaltyFeature(royaltyArray);
                                        scFeature.FeatureName = FeatureName.Royalty;
                                        scFeature.FeatureFeatures = royaltyFeature;

                                        featuresList.Add(scFeature);
                                        break;
                                    case FeatureName.Token:
                                        {
                                            var tokenObject = repl.Run(@"GetTokenDetails()").Value;
                                            if (tokenObject != null)
                                            {
                                                var tokenObjectSerialized = JsonConvert.SerializeObject(tokenObject);
                                                var tokenData = JsonConvert.DeserializeObject<Token>(tokenObjectSerialized);
                                                if (tokenData != null)
                                                {
                                                    var tokenFeature = TokenFeature.CreateTokenFeature(tokenData);
                                                    scFeature.FeatureName = FeatureName.Token;
                                                    scFeature.FeatureFeatures = tokenFeature;
                                                    featuresList.Add(scFeature);
                                                    smartContractMain.IsToken = true;
                                                }
                                            }
                                            break;
                                        }
                                    case FeatureName.Tokenization:
                                        {
                                            var assetName = repl.Run(@"AssetName").Value;
                                            var assetTicker = repl.Run(@"AssetTicker").Value;
                                            var depositAddress = repl.Run(@"DepositAddress").Value;
                                            var pubKeyProofs = repl.Run(@"GetPublicKeyProofs()").Value;
                                            var imageBase = repl.Run(@"GetImageBase()").Value != null ? repl.Run(@"GetImageBase()").Value.ToString() : "default";

                                            if (assetName != null && assetTicker != null && depositAddress != null && pubKeyProofs != null)
                                            {
                                                TokenizationFeature tokenizationFeature = new TokenizationFeature
                                                {
                                                    AssetName = assetName.ToString(),
                                                    AssetTicker = assetTicker.ToString(),
                                                    PublicKeyProofs = pubKeyProofs.ToString(),
                                                    DepositAddress = depositAddress.ToString(),
                                                    ImageBase = imageBase
                                                    
                                                };

                                                scFeature.FeatureName = FeatureName.Tokenization;
                                                scFeature.FeatureFeatures = tokenizationFeature;

                                                featuresList.Add(scFeature);
                                            }

                                            break;
                                        }
                                    case FeatureName.MultiAsset:
                                        var multiAssetList = new List<string>();
                                        var multiAssetCount = Convert.ToInt32(repl.Run(@"MultiAssetCount").Value.ToString());
                                        for (int i = 1; i <= multiAssetCount; i++)
                                        {
                                            var funcLetter = FunctionNameUtility.GetFunctionLetter(i);
                                            var ma = repl.Run(@"MultiAsset" + funcLetter + "()").Value.ToString();
                                            multiAssetList.Add(ma);
                                        }

                                        var multiAssetFeatureList = MultiAssetFeature.GetMultiAssetFeature(multiAssetList);
                                        scFeature.FeatureName = FeatureName.MultiAsset;
                                        scFeature.FeatureFeatures = multiAssetFeatureList;
                                        featuresList.Add(scFeature);
                                        break;
                                    case FeatureName.Evolving:
                                        var evolveList = new List<string>();
                                        var evolveCount = Convert.ToInt32(repl.Run(@"EvolveStates()").Value.ToString());
                                        Dictionary<int, object?> evoPropertiesDict = new Dictionary<int, object?>();
                                        for (int i = 1; i <= evolveCount; i++)
                                        {
                                            var funcLetter = FunctionNameUtility.GetFunctionLetter(i);
                                            var ev = repl.Run(@"EvolveState" + funcLetter + "()").Value.ToString();
                                            evolveList.Add(ev);

                                            var evP = repl.Run($"getProperties(EvolveState{funcLetter}Properties)").Value;
                                            if (evP != null)
                                            {
                                                evoPropertiesDict.Add(i, evP);
                                            }
                                        }

                                        var evolveFeatureList = EvolvingFeature.GetEvolveFeature(evolveList, evoPropertiesDict);
                                        var isDynamic = (bool)repl.Run(@"EvolveDynamic").Value;

                                        if (isDynamic == true)
                                        {
                                            var blockHeight = VerifiedXCore.Services.ContractClock.TipHeight().ToString(); // in a block: the block before it, not this node's tip
                                            var evolveState = (int)repl.Run(@"DynamicEvolve(1, " + blockHeight + ")").Value;

                                            var evolveFeature = evolveFeatureList.Where(x => x.EvolutionState == evolveState).FirstOrDefault();
                                            if (evolveFeature != null)
                                            {
                                                evolveFeature.IsCurrentState = true;
                                            }
                                        }

                                        scFeature.FeatureName = FeatureName.Evolving;
                                        scFeature.FeatureFeatures = evolveFeatureList;
                                        featuresList.Add(scFeature);
                                        break;
                                    default:
                                        break;
                                }

                            }
                        }
                        else /////////////////////////////////////////////////////////////////////////////////////////////////////
                        {
                            SmartContractFeatures scFeature = new SmartContractFeatures();
                            var featureName = (FeatureName)Convert.ToInt32(feats);
                            switch (featureName)
                            {
                                case FeatureName.Royalty:
                                    var royaltyData = repl.Run(@"NftMain(""getroyaltydata"")").Value.ToString();
                                    var royaltyArray = royaltyData.Split(new string[] { "|->" }, StringSplitOptions.None);
                                    var royaltyFeature = RoyaltyFeature.GetRoyaltyFeature(royaltyArray);
                                    scFeature.FeatureName = FeatureName.Royalty;
                                    scFeature.FeatureFeatures = royaltyFeature;

                                    featuresList.Add(scFeature);
                                    break;
                                case FeatureName.Token:
                                    {
                                        var tokenObject = repl.Run(@"GetTokenDetails()").Value;
                                        if (tokenObject != null)
                                        {
                                            var tokenObjectSerialized = JsonConvert.SerializeObject(tokenObject);
                                            var tokenData = JsonConvert.DeserializeObject<Token>(tokenObjectSerialized);
                                            if (tokenData != null)
                                            {
                                                var tokenFeature = TokenFeature.CreateTokenFeature(tokenData);
                                                scFeature.FeatureName = FeatureName.Token;
                                                scFeature.FeatureFeatures = tokenFeature;
                                                featuresList.Add(scFeature);
                                                smartContractMain.IsToken = true;
                                            }
                                        }
                                        break;
                                    }

                                case FeatureName.Tokenization:
                                    {
                                        var assetName = repl.Run(@"AssetName").Value;
                                        var assetTicker = repl.Run(@"AssetTicker").Value;
                                        var depositAddress = repl.Run(@"DepositAddress").Value;
                                        var pubKeyProofs = repl.Run(@"GetPublicKeyProofs()").Value;
                                        var imageBase = repl.Run(@"GetImageBase()").Value != null ? repl.Run(@"GetImageBase()").Value.ToString() : "default";

                                        if (assetName != null && assetTicker != null && depositAddress != null && pubKeyProofs != null)
                                        {
                                            TokenizationFeature tokenizationFeature = new TokenizationFeature
                                            {
                                                AssetName = assetName.ToString(),
                                                AssetTicker = assetTicker.ToString(),
                                                PublicKeyProofs = pubKeyProofs.ToString(),
                                                DepositAddress = depositAddress.ToString(),
                                                ImageBase = imageBase
                                            };

                                            scFeature.FeatureName = FeatureName.Tokenization;
                                            scFeature.FeatureFeatures = tokenizationFeature;

                                            featuresList.Add(scFeature);
                                        }

                                        break;
                                    }
                                case FeatureName.MultiAsset:
                                    var multiAssetList = new List<string>();
                                    var multiAssetCount = Convert.ToInt32(repl.Run(@"MultiAssetCount").Value.ToString());
                                    for (int i = 1; i <= multiAssetCount; i++)
                                    {
                                        var funcLetter = FunctionNameUtility.GetFunctionLetter(i);
                                        var ma = repl.Run(@"MultiAsset" + funcLetter + "()").Value.ToString();
                                        multiAssetList.Add(ma);
                                    }
                                    var multiAssetFeatureList = MultiAssetFeature.GetMultiAssetFeature(multiAssetList);
                                    scFeature.FeatureName = FeatureName.MultiAsset;
                                    scFeature.FeatureFeatures = multiAssetFeatureList;
                                    featuresList.Add(scFeature);
                                    break;
                                case FeatureName.Evolving:
                                    var evolveList = new List<string>();
                                    Dictionary<int, object?> evoPropertiesDict = new Dictionary<int, object?>();
                                    var evolveCount = Convert.ToInt32(repl.Run(@"EvolveStates()").Value.ToString());
                                    for (int i = 1; i <= evolveCount; i++)
                                    {
                                        var funcLetter = FunctionNameUtility.GetFunctionLetter(i);
                                        var ev = repl.Run(@"EvolveState" + funcLetter + "()").Value.ToString();
                                        evolveList.Add(ev);

                                        var evP = repl.Run($"getProperties(EvolveState{funcLetter}Properties)").Value;
                                        if (evP != null)
                                        {
                                            evoPropertiesDict.Add(i, evP);
                                        }
                                    }

                                    var evolveFeatureList = EvolvingFeature.GetEvolveFeature(evolveList, evoPropertiesDict);

                                    var isDynamic = (bool)repl.Run(@"EvolveDynamic").Value;

                                    if (isDynamic == true)
                                    {
                                        var blockHeight = VerifiedXCore.Services.ContractClock.TipHeight().ToString(); // in a block: the block before it, not this node's tip
                                        var evolveState = (int)repl.Run(@"DynamicEvolve(1, " + blockHeight + ")").Value;

                                        var evolveFeature = evolveFeatureList.Where(x => x.EvolutionState == evolveState).FirstOrDefault();
                                        if (evolveFeature != null)
                                        {
                                            evolveFeature.IsCurrentState = true;

                                        }

                                        var evoDynamicList = evolveFeatureList.Where(x => x.EvolveBlockHeight != null || x.EvolveDate != null).ToList();
                                        if (evoDynamicList.Count() > 0)
                                        {
                                            foreach (var evo in evoDynamicList)
                                            {
                                                var update = evolveFeatureList.Where(x => x.EvolutionState == evo.EvolutionState).FirstOrDefault();
                                                if (update != null)
                                                    update.IsDynamic = true;
                                            }
                                        }

                                    }

                                    scFeature.FeatureName = FeatureName.Evolving;
                                    scFeature.FeatureFeatures = evolveFeatureList;
                                    featuresList.Add(scFeature);
                                    break;
                                default:
                                    break;
                            }
                        }

                        smartContractMain.Features = featuresList;
                    }

                    budget.Dispose(); // the read is done: whether the contract is a vault is asked within a budget of its own
                    if (chainUid != null)
                    {
                        smartContractMain.SmartContractUID = chainUid; // the local text names the id the copy is kept under
                        if (FitReadCopy(smartContractMain, chainUid, scText) is { } why)
                        {
                            NoteRefused(chainUid, scText);
                            SCLogUtility.Log($"The wallet keeps no copy of contract {chainUid}: {why}.", "SmartContractMain.CreateSmartContractAsync()");
                            return false;
                        }
                    }
                    var result = await SmartContractWriterService.WriteSmartContractFromTX(smartContractMain);
                    if (chainUid != null) return SaveReadCopy(result.Item2, chainUid, scText, result.Item1);
                    SaveSmartContract(result.Item2, result.Item1);
                    return true;
                }
                catch (Exception ex) when (ex is VerifiedXCore.Trillium.ContractReadLimitException or global::Trillium.CodeAnalysis.EvaluationLimitException)
                {
                    SCLogUtility.Log($"A contract was not saved, reading it takes too much: {ex.Message}", "SmartContractMain.CreateSmartContractAsync()");
                    return false;
                }
                catch (Exception ex)
                {
                    return false;
                }
            }
        }

        /// <summary>Tests only: runs as a contract is decompiled (a fault of the decompiler or of this node).</summary>
        internal static Action<string>? DecompileForTests;

        /// <summary>
        /// Reads a contract body by running it. While a transaction is judged from Globals.StoredReadBudgetHeight the read
        /// runs within a budget of its own (<see cref="VerifiedXCore.Trillium.ContractReadScope"/>), and a limit that stops
        /// it, of the budget or of a run, is thrown as ContractReadLimitException and refuses the transaction.
        /// </summary>
        public static SmartContractMain GenerateSmartContractInMemory(string scText) => GenerateSmartContractInMemory(scText, out _);

        /// <summary>
        /// As <see cref="GenerateSmartContractInMemory(string)"/>, giving the read work its budget counted and the length of the
        /// code (<see cref="VerifiedXCore.Trillium.ContractReadUnits"/>): none when it ran without one (no read budget open).
        /// <paramref name="readUnits"/> is set to the work spent also when the read fails with anything but a limit's stop,
        /// before that is thrown on: a body can run a long while and then fail, and that work counts as a finished read's.
        /// </summary>
        internal static SmartContractMain GenerateSmartContractInMemory(string scText, out VerifiedXCore.Trillium.ContractReadUnits readUnits)
        {
            readUnits = default;
            using var budget = VerifiedXCore.Trillium.ContractReadScope.BudgetForRead();
            if (budget == null)
                return ReadInMemory(scText, null);
            // Each read has a budget of its own, so whether one is stopped depends on the body and the height it is judged
            // for. At admission (no block clock) a stop is kept a short while (RefusedReadSeconds), for every reader of the
            // body: the same stop refuses the transaction again without reading, where each refused call against an
            // over-budget stored body (an owner's empty Update(), say) read it in full, once for each rule that reads it.
            // Never in a block, which reads under its own clock every time.
            var digest = VerifiedXCore.Services.ContractClock.IsSet ? null : VerifiedXCore.Services.LedgerIntegrityRules.BodyDigest(scText);
            var refusedKey = digest == null ? null : $"{digest}|{VerifiedXCore.Trillium.ContractReadScope.Height}";
            if (refusedKey != null && RefusedReads.TryGet(refusedKey, out var refused) && refused.Until > VerifiedXCore.Utilities.TimeUtil.GetTime())
                throw VerifiedXCore.Trillium.ContractReadScope.Note(refused.Why);
            // A read that fails with anything else (a feature list that is not a number) fails again alike as long as what the
            // code can see is the same: failed twice, it is kept as long, and fails again with the same units and without
            // reading. Never in a block either.
            var tip = VerifiedXCore.Services.ContractClock.HeightNow();
            var failedKey = digest != null && VerifiedXCore.Services.LedgerIntegrityRules.ReadDependsOn(scText, digest, tip) is { } seen ? $"{refusedKey}|{seen}" : null;
            if (failedKey != null && FailedReads.TryGet(failedKey, out var failed) && failed.Times >= 2 && failed.Until > VerifiedXCore.Utilities.TimeUtil.GetTime())
            {
                readUnits = failed.Units;
                if (failed.HeightHanded) VerifiedXCore.Services.ContractClock.TipHeight(); // as the read would have been handed it
                throw new InvalidOperationException(failed.Why);
            }
            var heightMark = VerifiedXCore.Services.ContractClock.HeightMark;
            try
            {
                var read = ReadInMemory(scText, budget);
                readUnits = VerifiedXCore.Trillium.ContractReadUnits.Of(budget, VerifiedXCore.Services.LedgerIntegrityRules.BodyTextUnits(scText));
                return read;
            }
            catch (VerifiedXCore.Trillium.ContractReadLimitException ex) { throw Refused(refusedKey, ex.Message); }
            catch (global::Trillium.CodeAnalysis.EvaluationLimitException ex) { throw Refused(refusedKey, ex.Message); }
            catch (Exception ex)
            {
                readUnits = VerifiedXCore.Trillium.ContractReadUnits.Of(budget, VerifiedXCore.Services.LedgerIntegrityRules.BodyTextUnits(scText));
                var handed = VerifiedXCore.Services.ContractClock.HeightHandedSince(heightMark);
                if (failedKey != null && (handed == null || handed == tip) && !StateData.IsNodeLocalFault(ex)) // never a fault of this node
                {
                    var now = VerifiedXCore.Utilities.TimeUtil.GetTime();
                    var times = FailedReads.TryGet(failedKey, out var before) && before.Until > now ? before.Times + 1 : 1;
                    FailedReads.Set(failedKey, (now + RefusedReadSeconds, times, ex.Message.Length > 200 ? ex.Message[..200] : ex.Message, readUnits, handed != null));
                }
                throw;
            }
        }

        /// <summary>How long, in seconds, admission keeps a body's read that a limit stopped (<see cref="GenerateSmartContractInMemory(string, out VerifiedXCore.Trillium.ContractReadUnits)"/>).</summary>
        internal const long RefusedReadSeconds = 30;

        /// <summary>Bodies whose read a limit stopped at admission, by digest and height: until when, and why.</summary>
        private static readonly VerifiedXCore.Utilities.TwoGenerationCache<string, (long Until, string Why)> RefusedReads = new(4_096, StringComparer.Ordinal);

        private static VerifiedXCore.Trillium.ContractReadLimitException Refused(string? key, string why)
        {
            if (key != null) RefusedReads.Set(key, (VerifiedXCore.Utilities.TimeUtil.GetTime() + RefusedReadSeconds, why));
            return VerifiedXCore.Trillium.ContractReadScope.Note(why);
        }

        /// <summary>
        /// Bodies whose read failed at admission other than by a limit, by digest, height and what the code can see
        /// (LedgerIntegrityRules.ReadDependsOn): until when, how often in a row, why, the units it spent, and whether the code
        /// was handed the chain height. Taken from the second failure on: one alone may have been this node's.
        /// </summary>
        private static readonly VerifiedXCore.Utilities.TwoGenerationCache<string, (long Until, int Times, string Why, VerifiedXCore.Trillium.ContractReadUnits Units, bool HeightHanded)> FailedReads = new(4_096, StringComparer.Ordinal);

        /// <summary>Tests only: forgets every kept stop and failure.</summary>
        internal static void ForgetRefusedReads() { RefusedReads.Clear(); FailedReads.Clear(); }

        private static SmartContractMain ReadInMemory(string scText, VerifiedXCore.Trillium.ContractReadBudget? budget)
        {
            DecompileForTests?.Invoke(scText);
            var byteArrayFromBase64 = scText.FromBase64ToByteArray();
            var decompressedByteArray = SmartContractUtility.Decompress(byteArrayFromBase64);
            var textFromByte = Encoding.Unicode.GetString(decompressedByteArray);
            // The runner treats a one-line text that starts with '#' as a console command, and one of those reads and
            // runs a file from this node's own disk (#load). A contract body is code, never a command.
            if (textFromByte.TrimStart().StartsWith("#", StringComparison.Ordinal))
                throw new InvalidOperationException("A contract body cannot be a console command.");
            // Within a read's own budget the work its calls lay out is counted for every run, as the carried-body rules
            // count it (the clock calls a block answers with code included). Outside a block's clock (admission) the
            // body is counted as the next block will compile it, with the clock function written in front of it, so
            // what admission takes a block can include.
            if (budget != null)
            {
                budget.BodyText = VerifiedXCore.Trillium.ContractReadWork.TextUnits(textFromByte);
                var tree = VerifiedXCore.Services.LedgerIntegrityRules.ParseContractBody(textFromByte);
                budget.CallWorkPerRun = VerifiedXCore.Services.LedgerIntegrityRules.ContractCallWork(tree.Root).Work;
                if (!VerifiedXCore.Services.ContractClock.IsSet && VerifiedXCore.Trillium.ContractReadScope.Height is long height)
                    budget.BodyCompileWork = VerifiedXCore.Services.LedgerIntegrityRules.ClockCompileWork(textFromByte, tree.Root, height);
            }

            var repl = new TrilliumRepl();
            repl.Run("#reset");
            repl.Run(VerifiedXCore.Services.ContractClock.Prepare(textFromByte)); // in a block: the block's time, not this node's clock

            var scUID = repl.Run(@"GetNFTId()").Value.ToString();
            var features = repl.Run(@"GetNFTFeatures()").Value.ToString();

            var minterName = repl.Run(@"MinterName").Value.ToString();
            var name = repl.Run(@"Name").Value.ToString();
            var description = repl.Run(@"Description").Value.ToString();
            var minterAddress = repl.Run(@"MinterAddress").Value.ToString();
            var fileSize = Convert.ToInt32(repl.Run(@"FileSize").Value.ToString());
            var fileName = repl.Run(@"FileName").Value.ToString();
            var assetAuthorName = repl.Run(@"AssetAuthorName").Value.ToString();
            var scVersion = repl.Run(@"SCVersion").Value != null ? (int)repl.Run(@"SCVersion").Value : 0;
            var properties = repl.Run(@"getProperties(Properties)").Value;

            var mainData = repl.Run(@"NftMain(""nftdata"")").Value.ToString();
            var mainDataArray = mainData.Split(new string[] { "|->" }, StringSplitOptions.None);

            var assetData = repl.Run(@"NftMain(""getnftassetdata"")").Value.ToString();
            var assetDataArray = assetData.Split(new string[] { "|->" }, StringSplitOptions.None);

            var smartContractMain = GetSmartContractMain(name, description, minterAddress, minterName, scUID, features, scVersion);
            
            var extension = !string.IsNullOrWhiteSpace(fileName) ? Path.GetExtension(fileName) : "";
            var smartContractAssset = SmartContractAsset.GetSmartContractAsset(assetAuthorName, fileName, "Asset Folder", extension, fileSize);
            smartContractMain.SmartContractAsset = smartContractAssset;

            if (properties != null)
            {
                smartContractMain.Properties = (Dictionary<string, string>)properties;
            }

            if (!string.IsNullOrWhiteSpace((string)features))
            {
                List<SmartContractFeatures> featuresList = new List<SmartContractFeatures>();
                var feats = (string)features;
                if (feats.Contains(":"))
                {
                    var featureList = feats.Split(':');
                    foreach (var feature in featureList)
                    {
                        SmartContractFeatures scFeature = new SmartContractFeatures();
                        var featureName = (FeatureName)Convert.ToInt32(feature);
                        switch (featureName)
                        {
                            case FeatureName.Royalty:
                                var royaltyData = repl.Run(@"NftMain(""getroyaltydata"")").Value.ToString();
                                var royaltyArray = royaltyData.Split(new string[] { "|->" }, StringSplitOptions.None);
                                var royaltyFeature = RoyaltyFeature.GetRoyaltyFeature(royaltyArray);
                                scFeature.FeatureName = FeatureName.Royalty;
                                scFeature.FeatureFeatures = royaltyFeature;

                                featuresList.Add(scFeature);
                                break;

                            case FeatureName.Token:
                                {
                                    var tokenObject = repl.Run(@"GetTokenDetails()").Value;
                                    if (tokenObject != null)
                                    {
                                        var tokenObjectSerialized = JsonConvert.SerializeObject(tokenObject);
                                        var tokenData = JsonConvert.DeserializeObject<Token>(tokenObjectSerialized);
                                        if (tokenData != null)
                                        {
                                            var tokenFeature = TokenFeature.CreateTokenFeature(tokenData);
                                            scFeature.FeatureName = FeatureName.Token;
                                            scFeature.FeatureFeatures = tokenFeature;
                                            featuresList.Add(scFeature);
                                            smartContractMain.IsToken = true;
                                        }
                                    }
                                    break;
                                }
                            case FeatureName.Tokenization:
                                {
                                    var assetName = repl.Run(@"AssetName").Value != null ? (string)repl.Run(@"AssetName").Value : "vBTC Token";
                                    var assetTicket = repl.Run(@"AssetTicker").Value != null ? (string)repl.Run(@"AssetTicker").Value : "BTC";
                                    var depositAddress = repl.Run(@"DepositAddress").Value != null ? (string)repl.Run(@"DepositAddress").Value : "ERROR";
                                    var proofs =  repl.Run(@"GetPublicKeyProofs()").Value != null ? repl.Run(@"GetPublicKeyProofs()").Value.ToString() : "ERROR";
                                    var imageBase = repl.Run(@"GetImageBase()").Value != null ? repl.Run(@"GetImageBase()").Value.ToString() : "default";

                                    var tokenizationFeature = new TokenizationFeature { 
                                        AssetName = assetName,
                                        AssetTicker = assetTicket,
                                        DepositAddress = depositAddress,
                                        PublicKeyProofs = proofs,
                                        ImageBase = imageBase
                                    };

                                    scFeature.FeatureName = FeatureName.Tokenization;
                                    scFeature.FeatureFeatures = tokenizationFeature;
                                    featuresList.Add(scFeature);
                                    break;
                                }
                            case FeatureName.TokenizationV2:
                                {
                                    var v2AssetName = repl.Run(@"AssetName").Value != null ? (string)repl.Run(@"AssetName").Value : "vBTC Token";
                                    var v2AssetTicker = repl.Run(@"AssetTicker").Value != null ? (string)repl.Run(@"AssetTicker").Value : "BTC";
                                    var v2DepositAddress = repl.Run(@"DepositAddress").Value != null ? (string)repl.Run(@"DepositAddress").Value : "";
                                    var v2Version = repl.Run(@"TokenizationVersion").Value != null ? (int)repl.Run(@"TokenizationVersion").Value : 2;
                                    var v2Threshold = repl.Run(@"RequiredThreshold").Value != null ? (int)repl.Run(@"RequiredThreshold").Value : 0;
                                    var v2ProofBlockHeight = repl.Run(@"ProofBlockHeight").Value != null ? Convert.ToInt64(repl.Run(@"ProofBlockHeight").Value.ToString()) : 0L;
                                    var v2FrostGroupKey = repl.Run(@"GetFrostGroupPublicKey()").Value != null ? repl.Run(@"GetFrostGroupPublicKey()").Value.ToString() : "";
                                    var v2CeremonyId = repl.Run(@"GetCeremonyId()").Value != null ? repl.Run(@"GetCeremonyId()").Value.ToString() : "";
                                    var v2ValidatorSnapshot = repl.Run(@"GetValidatorSnapshot()").Value != null ? repl.Run(@"GetValidatorSnapshot()").Value.ToString() : "";
                                    var v2DkgProofRaw = repl.Run(@"GetDKGProof()").Value != null ? repl.Run(@"GetDKGProof()").Value.ToString() : "";
                                    var v2ImageBase = repl.Run(@"GetImageBase()").Value != null ? repl.Run(@"GetImageBase()").Value.ToString() : "default";
                                    // S3C (§5.4): absent getter → null Value → defaults (IsS3C=false, Linked=null) for pre-S3C contracts
                                    var v2IsS3C = (repl.Run(@"GetIsStC()").Value != null ? repl.Run(@"GetIsStC()").Value.ToString() : "false") == "true";
                                    var v2LinkedRaw = repl.Run(@"GetLinkedContractUID()").Value != null ? repl.Run(@"GetLinkedContractUID()").Value.ToString() : "";
                                    string? v2LinkedContractUID = string.IsNullOrEmpty(v2LinkedRaw) ? null : v2LinkedRaw;

                                    // Parse DKG proof (format: "proof|->blockHeight")
                                    var v2DkgProof = "";
                                    if (!string.IsNullOrEmpty(v2DkgProofRaw) && v2DkgProofRaw.Contains("|->"))
                                    {
                                        var dkgParts = v2DkgProofRaw.Split(new string[] { "|->" }, StringSplitOptions.None);
                                        v2DkgProof = dkgParts[0];
                                    }
                                    else
                                    {
                                        v2DkgProof = v2DkgProofRaw;
                                    }

                                    // Parse validator snapshot (comma-separated)
                                    var v2ValidatorList = new List<string>();
                                    if (!string.IsNullOrEmpty(v2ValidatorSnapshot))
                                    {
                                        v2ValidatorList = v2ValidatorSnapshot.Split(',', StringSplitOptions.RemoveEmptyEntries).ToList();
                                    }

                                    var tokenizationV2Feature = new TokenizationV2Feature
                                    {
                                        AssetName = v2AssetName,
                                        AssetTicker = v2AssetTicker,
                                        DepositAddress = v2DepositAddress,
                                        Version = v2Version,
                                        FrostGroupPublicKey = v2FrostGroupKey,
                                        ValidatorAddressesSnapshot = v2ValidatorList,
                                        RequiredThreshold = v2Threshold,
                                        DKGProof = v2DkgProof,
                                        ProofBlockHeight = v2ProofBlockHeight,
                                        CeremonyId = v2CeremonyId,
                                        ImageBase = v2ImageBase,
                                        IsS3C = v2IsS3C,
                                        LinkedContractUID = v2LinkedContractUID
                                    };

                                    scFeature.FeatureName = FeatureName.TokenizationV2;
                                    scFeature.FeatureFeatures = tokenizationV2Feature;
                                    featuresList.Add(scFeature);
                                    break;
                                }
                            case FeatureName.MultiAsset:
                                var multiAssetList = new List<string>();
                                var multiAssetCount = Convert.ToInt32(repl.Run(@"MultiAssetCount").Value.ToString());
                                for (int i = 1; i <= multiAssetCount; i++)
                                {
                                    var funcLetter = FunctionNameUtility.GetFunctionLetter(i);
                                    var ma = repl.Run(@"MultiAsset" + funcLetter + "()").Value.ToString();
                                    multiAssetList.Add(ma);
                                }

                                var multiAssetFeatureList = MultiAssetFeature.GetMultiAssetFeature(multiAssetList);
                                scFeature.FeatureName = FeatureName.MultiAsset;
                                scFeature.FeatureFeatures = multiAssetFeatureList;
                                featuresList.Add(scFeature);
                                break;
                            case FeatureName.Evolving:
                                var evolveList = new List<string>();
                                Dictionary<int, object?> evoPropertiesDict = new Dictionary<int, object?>();
                                var evolveCount = Convert.ToInt32(repl.Run(@"EvolveStates()").Value.ToString());

                                var evolveState = repl.Run(@"GetCurrentEvolveState()");
                                var evoStateString = evolveState.Value.ToString().Replace("{*", "").Replace("}", "");
                                var evoStateNum = Convert.ToInt32(evoStateString);

                                for (int i = 1; i <= evolveCount; i++)
                                {
                                    var funcLetter = FunctionNameUtility.GetFunctionLetter(i);
                                    var ev = repl.Run(@"EvolveState" + funcLetter + "()").Value.ToString();
                                    evolveList.Add(ev);

                                    var evP = repl.Run($"getProperties(EvolveState{funcLetter}Properties)").Value;
                                    if (evP != null)
                                    {
                                        evoPropertiesDict.Add(i, evP);
                                    }
                                }

                                var evolveFeatureList = EvolvingFeature.GetEvolveFeature(evolveList, evoPropertiesDict, evoStateNum > 0 ? evoStateNum : null);

                                var isDynamic = (bool)repl.Run(@"EvolveDynamic").Value;

                                if (isDynamic == true)
                                {
                                    var blockHeight = VerifiedXCore.Services.ContractClock.TipHeight().ToString(); // in a block: the block before it, not this node's tip
                                    var evolveStateDynamic = (int)repl.Run(@"DynamicEvolve(1, " + blockHeight + ")").Value;

                                    var evolveFeature = evolveFeatureList.Where(x => x.EvolutionState == evolveStateDynamic).FirstOrDefault();
                                    if (evolveFeature != null)
                                    {
                                        var evoFeaturesList = evolveFeatureList.Where(x => x.IsCurrentState == true).ToList();
                                        foreach(var evoFeature in evoFeaturesList)
                                        {
                                            evoFeature.IsCurrentState = false;
                                        }
                                        evolveFeature.IsCurrentState = true;
                                        
                                    }


                                }

                                scFeature.FeatureName = FeatureName.Evolving;
                                scFeature.FeatureFeatures = evolveFeatureList;
                                featuresList.Add(scFeature);
                                break;
                            default:
                                break;
                        }

                    }
                }
                else
                {
                    SmartContractFeatures scFeature = new SmartContractFeatures();
                    var featureName = (FeatureName)Convert.ToInt32(feats);
                    switch (featureName)
                    {
                        case FeatureName.Royalty:
                            var royaltyData = repl.Run(@"NftMain(""getroyaltydata"")").Value.ToString();
                            var royaltyArray = royaltyData.Split(new string[] { "|->" }, StringSplitOptions.None);
                            var royaltyFeature = RoyaltyFeature.GetRoyaltyFeature(royaltyArray);
                            scFeature.FeatureName = FeatureName.Royalty;
                            scFeature.FeatureFeatures = royaltyFeature;

                            featuresList.Add(scFeature);
                            break;

                        case FeatureName.Token:
                            {
                                var tokenObject = repl.Run(@"GetTokenDetails()").Value;
                                if (tokenObject != null)
                                {
                                    var tokenObjectSerialized = JsonConvert.SerializeObject(tokenObject);
                                    var tokenData = JsonConvert.DeserializeObject<Token>(tokenObjectSerialized);
                                    if(tokenData != null)
                                    {
                                        var tokenFeature = TokenFeature.CreateTokenFeature(tokenData);
                                        scFeature.FeatureName = FeatureName.Token;
                                        scFeature.FeatureFeatures = tokenFeature;
                                        featuresList.Add(scFeature);
                                        smartContractMain.IsToken = true;
                                    }
                                }
                                break;
                            }
                        case FeatureName.Tokenization:
                            {
                                var assetName = repl.Run(@"AssetName").Value != null ? (string)repl.Run(@"AssetName").Value : "vBTC Token";
                                var assetTicket = repl.Run(@"AssetTicker").Value != null ? (string)repl.Run(@"AssetTicker").Value : "BTC";
                                var depositAddress = repl.Run(@"DepositAddress").Value != null ? (string)repl.Run(@"DepositAddress").Value : "ERROR";
                                var proofs = repl.Run(@"GetPublicKeyProofs()").Value.ToString();
                                var imageBase = repl.Run(@"GetImageBase()").Value != null ? repl.Run(@"GetImageBase()").Value.ToString() : "default";

                                var tokenizationFeature = new TokenizationFeature
                                {
                                    AssetName = assetName,
                                    AssetTicker = assetTicket,
                                    DepositAddress = depositAddress,
                                    PublicKeyProofs = proofs,
                                    ImageBase = imageBase
                                };

                                scFeature.FeatureName = FeatureName.Tokenization;
                                scFeature.FeatureFeatures = tokenizationFeature;
                                featuresList.Add(scFeature);
                                break;
                            }
                        case FeatureName.TokenizationV2:
                            {
                                var v2AssetName = repl.Run(@"AssetName").Value != null ? (string)repl.Run(@"AssetName").Value : "vBTC Token";
                                var v2AssetTicker = repl.Run(@"AssetTicker").Value != null ? (string)repl.Run(@"AssetTicker").Value : "BTC";
                                var v2DepositAddress = repl.Run(@"DepositAddress").Value != null ? (string)repl.Run(@"DepositAddress").Value : "";
                                var v2Version = repl.Run(@"TokenizationVersion").Value != null ? (int)repl.Run(@"TokenizationVersion").Value : 2;
                                var v2Threshold = repl.Run(@"RequiredThreshold").Value != null ? (int)repl.Run(@"RequiredThreshold").Value : 0;
                                var v2ProofBlockHeight = repl.Run(@"ProofBlockHeight").Value != null ? Convert.ToInt64(repl.Run(@"ProofBlockHeight").Value.ToString()) : 0L;
                                var v2FrostGroupKey = repl.Run(@"GetFrostGroupPublicKey()").Value != null ? repl.Run(@"GetFrostGroupPublicKey()").Value.ToString() : "";
                                var v2CeremonyId = repl.Run(@"GetCeremonyId()").Value != null ? repl.Run(@"GetCeremonyId()").Value.ToString() : "";
                                var v2ValidatorSnapshot = repl.Run(@"GetValidatorSnapshot()").Value != null ? repl.Run(@"GetValidatorSnapshot()").Value.ToString() : "";
                                var v2DkgProofRaw = repl.Run(@"GetDKGProof()").Value != null ? repl.Run(@"GetDKGProof()").Value.ToString() : "";
                                var v2ImageBase = repl.Run(@"GetImageBase()").Value != null ? repl.Run(@"GetImageBase()").Value.ToString() : "default";
                                // S3C (§5.4): absent getter → null Value → defaults (IsS3C=false, Linked=null) for pre-S3C contracts
                                var v2IsS3C = (repl.Run(@"GetIsStC()").Value != null ? repl.Run(@"GetIsStC()").Value.ToString() : "false") == "true";
                                var v2LinkedRaw = repl.Run(@"GetLinkedContractUID()").Value != null ? repl.Run(@"GetLinkedContractUID()").Value.ToString() : "";
                                string? v2LinkedContractUID = string.IsNullOrEmpty(v2LinkedRaw) ? null : v2LinkedRaw;

                                // Parse DKG proof (format: "proof|->blockHeight")
                                var v2DkgProof = "";
                                if (!string.IsNullOrEmpty(v2DkgProofRaw) && v2DkgProofRaw.Contains("|->"))
                                {
                                    var dkgParts = v2DkgProofRaw.Split(new string[] { "|->" }, StringSplitOptions.None);
                                    v2DkgProof = dkgParts[0];
                                }
                                else
                                {
                                    v2DkgProof = v2DkgProofRaw;
                                }

                                // Parse validator snapshot (comma-separated)
                                var v2ValidatorList = new List<string>();
                                if (!string.IsNullOrEmpty(v2ValidatorSnapshot))
                                {
                                    v2ValidatorList = v2ValidatorSnapshot.Split(',', StringSplitOptions.RemoveEmptyEntries).ToList();
                                }

                                var tokenizationV2Feature = new TokenizationV2Feature
                                {
                                    AssetName = v2AssetName,
                                    AssetTicker = v2AssetTicker,
                                    DepositAddress = v2DepositAddress,
                                    Version = v2Version,
                                    FrostGroupPublicKey = v2FrostGroupKey,
                                    ValidatorAddressesSnapshot = v2ValidatorList,
                                    RequiredThreshold = v2Threshold,
                                    DKGProof = v2DkgProof,
                                    ProofBlockHeight = v2ProofBlockHeight,
                                    CeremonyId = v2CeremonyId,
                                    ImageBase = v2ImageBase,
                                    IsS3C = v2IsS3C,
                                    LinkedContractUID = v2LinkedContractUID
                                };

                                scFeature.FeatureName = FeatureName.TokenizationV2;
                                scFeature.FeatureFeatures = tokenizationV2Feature;
                                featuresList.Add(scFeature);
                                break;
                            }
                        case FeatureName.MultiAsset:
                            var multiAssetList = new List<string>();
                            var multiAssetCount = Convert.ToInt32(repl.Run(@"MultiAssetCount").Value.ToString());
                            for (int i = 1; i <= multiAssetCount; i++)
                            {
                                var funcLetter = FunctionNameUtility.GetFunctionLetter(i);
                                var ma = repl.Run(@"MultiAsset" + funcLetter + "()").Value.ToString();
                                multiAssetList.Add(ma);
                            }
                            var multiAssetFeatureList = MultiAssetFeature.GetMultiAssetFeature(multiAssetList);
                            scFeature.FeatureName = FeatureName.MultiAsset;
                            scFeature.FeatureFeatures = multiAssetFeatureList;
                            featuresList.Add(scFeature);
                            break;
                        case FeatureName.Evolving:
                            var evolveList = new List<string>();
                            Dictionary<int, object?> evoPropertiesDict = new Dictionary<int, object?>();
                            var evolveCount = Convert.ToInt32(repl.Run(@"EvolveStates()").Value.ToString());
                            for (int i = 1; i <= evolveCount; i++)
                            {
                                var funcLetter = FunctionNameUtility.GetFunctionLetter(i);
                                var ev = repl.Run(@"EvolveState" + funcLetter + "()").Value.ToString();
                                evolveList.Add(ev);

                                var evP = repl.Run($"getProperties(EvolveState{funcLetter}Properties)").Value;
                                if (evP != null)
                                {
                                    evoPropertiesDict.Add(i, evP);
                                }
                            }
                            var evolveState = repl.Run(@"GetCurrentEvolveState()");
                            var evoStateString = evolveState.Value.ToString().Replace("{*", "").Replace("}", "");
                            var evoStateNum = Convert.ToInt32(evoStateString);

                            var evolveFeatureList = EvolvingFeature.GetEvolveFeature(evolveList, evoPropertiesDict, evoStateNum > 0 ? evoStateNum : null);

                            var isDynamic = (bool)repl.Run(@"EvolveDynamic").Value;

                            if (isDynamic == true)
                            {
                                var blockHeight = VerifiedXCore.Services.ContractClock.TipHeight().ToString(); // in a block: the block before it, not this node's tip
                                var evolveStateDynamic = (int)repl.Run(@"DynamicEvolve(1, " + blockHeight + ")").Value;

                                var evolveFeature = evolveFeatureList.Where(x => x.EvolutionState == evolveStateDynamic).FirstOrDefault();
                                if (evolveFeature != null)
                                {
                                    evolveFeature.IsCurrentState = true;
                                }
                            }

                            scFeature.FeatureName = FeatureName.Evolving;
                            scFeature.FeatureFeatures = evolveFeatureList;
                            featuresList.Add(scFeature);
                            break;
                        default:
                            break;
                    }
                }

                smartContractMain.Features = featuresList;

            }
            return smartContractMain;
        }

        private static SmartContractMain GetSmartContractMain(string name, string desc, string minterAddress, string minterName, string smartContractUID, string features, int scVersion)
        {
            SmartContractMain scMain = new SmartContractMain();

            scMain.SmartContractUID = smartContractUID;
            scMain.Name = name;
            scMain.Description = desc;
            scMain.IsMinter = false;
            scMain.IsPublic = false;
            //scMain.Features = features;
            scMain.IsPublished = true;
            scMain.MinterName = minterName;
            scMain.MinterAddress = minterAddress;
            scMain.SCVersion = scVersion;

            return scMain;
        }


    }
}
