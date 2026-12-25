using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Services;
using VerifiedXCore.Trillium;
using VerifiedXCore.Utilities;
using System.Text;

namespace VerifiedXCore.Models.SmartContracts
{
    public class EvolvingFeature
    {
        public int EvolutionState { get; set; }
        public string Name { get; set; }
        public string Description { get; set; }
        public bool IsDynamic { get; set; } 
        public bool IsCurrentState { get; set; }
        public DateTime? EvolveDate { get; set; }
        public long? EvolveBlockHeight { get; set; }
        public SmartContractAsset? SmartContractAsset { get; set; }
        public Dictionary<string, string>? Properties { get; set; }

        #region GetEvolveFeature

        public static List<EvolvingFeature> GetEvolveFeature(List<string> eList, Dictionary<int, object?> evoPropDict, int? currentEvoState = null)
        {
            List<EvolvingFeature> evolveFeatures = new List<EvolvingFeature>();

            eList.ForEach(x => {
                EvolvingFeature evolveFeature = new EvolvingFeature();

                var evArray = x.Split(new string[] { "|->" }, StringSplitOptions.None);
                
                evolveFeature.EvolutionState = Convert.ToInt32(evArray[0].ToString());
                evolveFeature.Name = evArray[1].ToString();
                evolveFeature.Description = evArray[2].ToString();
                evolveFeature.Properties = evoPropDict.ContainsKey(evolveFeature.EvolutionState) ? (Dictionary<string, string>)evoPropDict[evolveFeature.EvolutionState] : null;
                if (currentEvoState != null)
                {
                    if(evolveFeature.EvolutionState == currentEvoState)
                    {
                        evolveFeature.IsCurrentState = true;
                    }
                }
                //evolveFeature.EvolveDate = 
                if (evArray.Count() == 6)
                {
                    var blockHeight = evArray[5].ToString();
                    if (!string.IsNullOrWhiteSpace(blockHeight))
                    {
                        evolveFeature.EvolveBlockHeight = Convert.ToInt64(evArray[5].ToString());
                        evolveFeature.IsDynamic = true;
                    }
                    else
                    {
                        evolveFeature.EvolveBlockHeight = null;
                    }
                }
                else
                {
                    evolveFeature.EvolveBlockHeight = null;
                }    
                

                //Custom vars
                var assetName = evArray[3].ToString();
                if(!string.IsNullOrWhiteSpace(assetName))
                {
                    SmartContractAsset scAsset = new SmartContractAsset { 
                        AssetAuthorName = "",
                        AssetId = Guid.NewGuid(),
                        Extension = "",
                        FileSize = 0,
                        Location = "",
                        Name = assetName,
                    };

                    evolveFeature.SmartContractAsset = scAsset;
                }
                else
                {
                    evolveFeature.SmartContractAsset = null;
                }    
                var evolveDateTicks = evArray[4].ToString();
                if(!string.IsNullOrWhiteSpace(evolveDateTicks))
                {
                    DateTime myDate = new DateTime(Convert.ToInt64(evolveDateTicks), DateTimeKind.Utc);
                    evolveFeature.EvolveDate = myDate;
                    evolveFeature.IsDynamic = true;
                }
                else
                {
                    evolveFeature.EvolveDate = null;
                }

                evolveFeatures.Add(evolveFeature);

            });

            return evolveFeatures;
        }

        #endregion

        #region GetNewEvolveState

        /// <summary>The most characters a contract may give as its state here: it is a number, within a mark.</summary>
        private const int MaxStateChars = 64;

        /// <summary>
        /// The code <paramref name="body"/> with the text it gives as its state replaced by the one it gives after the change. Both are
        /// whatever the code returns: where the result would be longer than a contract may be, nothing is written.
        /// </summary>
        private static string WithState(string body, string state, string newState)
        {
            if (state.Length is 0 or > MaxStateChars) throw new InvalidOperationException("The contract gives no state that can be found in its code.");
            var length = (long)body.Length;
            for (var at = body.IndexOf(state, StringComparison.Ordinal); at >= 0; at = body.IndexOf(state, at + state.Length, StringComparison.Ordinal))
                length += newState.Length - state.Length;
            if (length > LedgerIntegrityRules.MaxContractBodyChars)
                throw new InvalidOperationException("The contract's new state makes it longer than a contract may be.");
            return body.Replace(state, newState);
        }

        public static async Task<(bool, string)> GetNewEvolveState(string scText)
        {
            using var place = VerifiedXCore.Trillium.ContractRequestReads.Place(); // for a request: a few are read at a time, and none holds the text while it waits
            var byteArrayFromBase64 = scText.FromBase64ToByteArray();
            var decompressedByteArray = SmartContractUtility.Decompress(byteArrayFromBase64);
            var textFromByte = Encoding.Unicode.GetString(decompressedByteArray);

            using var budget = VerifiedXCore.Trillium.ContractReadBudget.Begin(); // the contract's code, within one read's budget
            var repl = new TrilliumRepl();
            repl.Run("#reset");
            repl.Run(textFromByte);

            var features = repl.Run(@"GetNFTFeatures()");
            if(features != null)
            {
                var featureList = features.Value.ToString();
                if(!string.IsNullOrWhiteSpace(featureList))
                {
                    if(featureList.Contains("0"))
                    {
                        var evolveState = repl.Run(@"GetCurrentEvolveState()").Value.ToString();
                        var evolveMaxState = repl.Run(@"EvolveStates()");

                        try
                        {
                            var currentEvoState = evolveState.Replace("{*", "").Replace("}", "");
                            var evolve = repl.Run(@"Evolve(" + currentEvoState + ")").Value.ToString();
                            if(evolve == "Failed to Evolve.")
                            {
                                return (false, "Failed to Evolve NFT");
                            }
                            var newEvolveState = repl.Run(@"GetCurrentEvolveState()").Value.ToString();

                            var newSCData = WithState(textFromByte, evolveState, newEvolveState);

                            return (true, newSCData);
                        }
                        catch(Exception ex)
                        {                            
                            return (false, "Failed to Evolve NFT");
                        }
                    }
                }
            }
            return (false, "Failed to Evolve NFT");
        }

        #endregion

        #region GetNewDevolveState
        public static async Task<(bool, string)> GetNewDevolveState(string scText)
        {
            using var place = VerifiedXCore.Trillium.ContractRequestReads.Place(); // for a request: a few are read at a time, and none holds the text while it waits
            var byteArrayFromBase64 = scText.FromBase64ToByteArray();
            var decompressedByteArray = SmartContractUtility.Decompress(byteArrayFromBase64);
            var textFromByte = Encoding.Unicode.GetString(decompressedByteArray);

            using var budget = VerifiedXCore.Trillium.ContractReadBudget.Begin(); // the contract's code, within one read's budget
            var repl = new TrilliumRepl();
            repl.Run("#reset");
            repl.Run(textFromByte);

            var features = repl.Run(@"GetNFTFeatures()");
            if (features != null)
            {
                var featureList = features.Value.ToString();
                if (!string.IsNullOrWhiteSpace(featureList))
                {
                    if (featureList.Contains("0"))
                    {
                        var evolveState = repl.Run(@"GetCurrentEvolveState()").Value.ToString();

                        try
                        {
                            var currentEvoState = evolveState.Replace("{*", "").Replace("}", "");
                            var evolve = repl.Run(@"Devolve(" + currentEvoState + ")").Value.ToString();
                            if (evolve == "Failed to Devolve.")
                            {
                                return (false, "Failed to Devolve NFT");
                            }
                            var newEvolveState = repl.Run(@"GetCurrentEvolveState()").Value.ToString();

                            var newSCData = WithState(textFromByte, evolveState, newEvolveState);

                            return (true, newSCData);
                        }
                        catch (Exception ex)
                        {
                            return (false, "Failed to Devolve NFT");
                        }
                    }
                }
            }
            return (false, "Failed to Devolve NFT");
        }

        #endregion

        #region GetNewSpecificState

        public static async Task<(bool, string)> GetNewSpecificState(string scText, int evoState)
        {
            using var place = VerifiedXCore.Trillium.ContractRequestReads.Place(); // for a request: a few are read at a time, and none holds the text while it waits
            var byteArrayFromBase64 = scText.FromBase64ToByteArray();
            var decompressedByteArray = SmartContractUtility.Decompress(byteArrayFromBase64);
            var textFromByte = Encoding.Unicode.GetString(decompressedByteArray);

            using var budget = VerifiedXCore.Trillium.ContractReadBudget.Begin(); // the contract's code, within one read's budget
            var repl = new TrilliumRepl();
            repl.Run("#reset");
            repl.Run(textFromByte);

            var features = repl.Run(@"GetNFTFeatures()");
            if (features != null)
            {
                var featureList = features.Value.ToString();
                if (!string.IsNullOrWhiteSpace(featureList))
                {
                    if (featureList.Contains("0"))
                    {
                        var evolveState = repl.Run(@"GetCurrentEvolveState()").Value.ToString();

                        try
                        {
                            var specEvoState = evoState.ToString();
                            var evolve = repl.Run(@"ChangeEvolveStateSpecific(" + specEvoState + ")").Value.ToString();
                            if (evolve == "Failed to Evolve.")
                            {
                                return (false, "Failed to Change State for NFT");
                            }
                            var newEvolveState = repl.Run(@"GetCurrentEvolveState()").Value.ToString();

                            var newSCData = WithState(textFromByte, evolveState, newEvolveState);

                            return (true, newSCData);
                        }
                        catch (Exception ex)
                        {
                            return (false, "Failed to Change State for NFT");
                        }
                    }
                }
            }
            return (false, "Failed to Change State for NFT");
        }

        #endregion

        #region EvolveNFT

        // Run as fire and forget from a block's incoming transactions: a fault in a call it cannot read is logged, never
        // left to end the process.
        // Each runs on past the caller (block apply waits for it only so long): inside DbBackgroundWork, so closing the
        // stores waits for it. While a close is under way the contract is not changed.
        public static void EvolveNFT(Transaction tx) => VerifiedXCore.Utilities.SafeTask.Forget(VerifiedXCore.Data.DbBackgroundWork.RunAsync(() => EvolveNFTAsync(tx)), "EvolvingFeature.EvolveNFT");

        private static async Task EvolveNFTAsync(Transaction tx)
        {
            using var budget = VerifiedXCore.Trillium.ContractReadBudget.Begin(); // the call's body, within one read's budget
            try { await EvolveNFTCore(tx); }
            catch (Exception ex) { ErrorLogUtility.LogError(ex.ToString(), "EvolvingFeature.EvolveNFT()"); }
        }

        private static async Task EvolveNFTCore(Transaction tx)
        {
            if (!string.IsNullOrWhiteSpace(tx.Data))
            {
                var scDataArray = JsonConvert.DeserializeObject<JArray>(tx.Data);
                if (scDataArray != null)
                {
                    var scData = scDataArray[0];
                    var data = (string?)scData["Data"];
                    var scUID = (string?)scData["ContractUID"];

                    var byteArrayFromBase64 = data.FromBase64ToByteArray();
                    var decompressedByteArray = SmartContractUtility.Decompress(byteArrayFromBase64);
                    var textFromByte = Encoding.Unicode.GetString(decompressedByteArray);

                    var repl = new TrilliumRepl();
                    repl.Run("#reset");
                    repl.Run(textFromByte);

                    var scMain = SmartContractMain.SmartContractData.GetSmartContract(scUID);
                    if(scMain != null)
                    {
                        var evolveFeatures = scMain.Features?.Where(x => x.FeatureName == FeatureName.Evolving).FirstOrDefault(); // none in a copy that keeps no texts
                        if (evolveFeatures != null)
                        {
                            try
                            {
                                var evolveState = repl.Run(@"GetCurrentEvolveState()");
                                var evoStateString = evolveState.Value.ToString().Replace("{*", "").Replace("}", "");
                                var evoStateNum = Convert.ToInt32(evoStateString);

                                if(evoStateNum > 0)
                                {
                                    SmartContractAsset evoAsset = new SmartContractAsset();
                                    List<EvolvingFeature> evolve = new List<EvolvingFeature>();
                                    var myArray = ((object[])evolveFeatures.FeatureFeatures).ToList();

                                    var newSCMain = await SmartContractReaderService.ReadSmartContract(scMain, evoStateNum);
                                    if(newSCMain.Item2 != null)
                                    {
                                        scMain.Features = newSCMain.Item2.Features;
                                        SmartContractMain.SmartContractData.UpdateSmartContract(scMain);
                                    }
                                    
                                }
                                else
                                {
                                    var newSCMain = await SmartContractReaderService.ReadSmartContract(scMain, null);
                                    if (newSCMain.Item2 != null)
                                    {
                                        scMain.Features = newSCMain.Item2.Features;
                                        SmartContractMain.SmartContractData.UpdateSmartContract(scMain);
                                    }
                                }
                            }
                            catch (Exception ex)
                            {

                            }
                        }
                    }
                }
            }
        }

        #endregion

        #region DevolveNFT
        public static void DevolveNFT(Transaction tx) => VerifiedXCore.Utilities.SafeTask.Forget(VerifiedXCore.Data.DbBackgroundWork.RunAsync(() => DevolveNFTAsync(tx)), "EvolvingFeature.DevolveNFT");

        private static async Task DevolveNFTAsync(Transaction tx)
        {
            using var budget = VerifiedXCore.Trillium.ContractReadBudget.Begin(); // the call's body, within one read's budget
            try { await DevolveNFTCore(tx); }
            catch (Exception ex) { ErrorLogUtility.LogError(ex.ToString(), "EvolvingFeature.DevolveNFT()"); }
        }

        private static async Task DevolveNFTCore(Transaction tx)
        {
            if (!string.IsNullOrWhiteSpace(tx.Data))
            {
                var scDataArray = JsonConvert.DeserializeObject<JArray>(tx.Data);
                if (scDataArray != null)
                {
                    var scData = scDataArray[0];
                    var data = (string?)scData["Data"];
                    var scUID = (string?)scData["ContractUID"];

                    var byteArrayFromBase64 = data.FromBase64ToByteArray();
                    var decompressedByteArray = SmartContractUtility.Decompress(byteArrayFromBase64);
                    var textFromByte = Encoding.Unicode.GetString(decompressedByteArray);

                    var repl = new TrilliumRepl();
                    repl.Run("#reset");
                    repl.Run(textFromByte);

                    var scMain = SmartContractMain.SmartContractData.GetSmartContract(scUID);
                    if (scMain != null)
                    {
                        var evolveFeatures = scMain.Features?.Where(x => x.FeatureName == FeatureName.Evolving).FirstOrDefault(); // none in a copy that keeps no texts
                        if (evolveFeatures != null)
                        {
                            try
                            {
                                var evolveState = repl.Run(@"GetCurrentEvolveState()");
                                var evoStateString = evolveState.Value.ToString().Replace("{*", "").Replace("}", "");
                                var evoStateNum = Convert.ToInt32(evoStateString);

                                if (evoStateNum > 0)
                                {
                                    SmartContractAsset evoAsset = new SmartContractAsset();
                                    List<EvolvingFeature> evolve = new List<EvolvingFeature>();
                                    var myArray = ((object[])evolveFeatures.FeatureFeatures).ToList();

                                    var newSCMain = await SmartContractReaderService.ReadSmartContract(scMain, evoStateNum);
                                    if (newSCMain.Item2 != null)
                                    {
                                        scMain.Features = newSCMain.Item2.Features;
                                        SmartContractMain.SmartContractData.UpdateSmartContract(scMain);
                                    }

                                }
                                else
                                {
                                    var newSCMain = await SmartContractReaderService.ReadSmartContract(scMain, null);
                                    if (newSCMain.Item2 != null)
                                    {
                                        scMain.Features = newSCMain.Item2.Features;
                                        SmartContractMain.SmartContractData.UpdateSmartContract(scMain);
                                    }
                                }


                            }
                            catch (Exception ex)
                            {

                            }
                        }
                    }
                }
            }
        }

        #endregion

        #region EvolveToSpecificStateNFT
        public static void EvolveToSpecificStateNFT(Transaction tx) => VerifiedXCore.Utilities.SafeTask.Forget(VerifiedXCore.Data.DbBackgroundWork.RunAsync(() => EvolveToSpecificStateNFTAsync(tx)), "EvolvingFeature.EvolveToSpecificStateNFT");

        private static async Task EvolveToSpecificStateNFTAsync(Transaction tx)
        {
            using var budget = VerifiedXCore.Trillium.ContractReadBudget.Begin(); // the call's body, within one read's budget
            try { await EvolveToSpecificStateNFTCore(tx); }
            catch (Exception ex) { ErrorLogUtility.LogError(ex.ToString(), "EvolvingFeature.EvolveToSpecificStateNFT()"); }
        }

        private static async Task EvolveToSpecificStateNFTCore(Transaction tx)
        {
            if (!string.IsNullOrWhiteSpace(tx.Data))
            {
                var scDataArray = JsonConvert.DeserializeObject<JArray>(tx.Data);
                if (scDataArray != null)
                {
                    var scData = scDataArray[0];
                    var data = (string?)scData["Data"];
                    var scUID = (string?)scData["ContractUID"];

                    var byteArrayFromBase64 = data.FromBase64ToByteArray();
                    var decompressedByteArray = SmartContractUtility.Decompress(byteArrayFromBase64);
                    var textFromByte = Encoding.Unicode.GetString(decompressedByteArray);

                    var repl = new TrilliumRepl();
                    repl.Run("#reset");
                    repl.Run(textFromByte);

                    var scMain = SmartContractMain.SmartContractData.GetSmartContract(scUID);
                    if (scMain != null)
                    {
                        var evolveFeatures = scMain.Features?.Where(x => x.FeatureName == FeatureName.Evolving).FirstOrDefault(); // none in a copy that keeps no texts
                        if (evolveFeatures != null)
                        {
                            try
                            {
                                var evolveState = repl.Run(@"GetCurrentEvolveState()");
                                var evoStateString = evolveState.Value.ToString().Replace("{*", "").Replace("}", "");
                                var evoStateNum = Convert.ToInt32(evoStateString);

                                if (evoStateNum > 0)
                                {
                                    SmartContractAsset evoAsset = new SmartContractAsset();
                                    List<EvolvingFeature> evolve = new List<EvolvingFeature>();
                                    var myArray = ((object[])evolveFeatures.FeatureFeatures).ToList();

                                    var newSCMain = await SmartContractReaderService.ReadSmartContract(scMain, evoStateNum);
                                    if (newSCMain.Item2 != null)
                                    {
                                        scMain.Features = newSCMain.Item2.Features;
                                        SmartContractMain.SmartContractData.UpdateSmartContract(scMain);
                                    }

                                }
                                else
                                {
                                    var newSCMain = await SmartContractReaderService.ReadSmartContract(scMain, 0);
                                    if (newSCMain.Item2 != null)
                                    {
                                        scMain.Features = newSCMain.Item2.Features;
                                        SmartContractMain.SmartContractData.UpdateSmartContract(scMain);
                                    }
                                }


                            }
                            catch (Exception ex)
                            {

                            }
                        }
                    }
                }
            }
        }

        #endregion
    }
}
