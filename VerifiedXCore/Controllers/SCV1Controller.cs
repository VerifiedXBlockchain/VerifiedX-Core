using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Models.DST;
using VerifiedXCore.Models.SmartContracts;
using VerifiedXCore.P2P;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Security.Principal;
using System.Text;
using System.Web;

namespace VerifiedXCore.Controllers
{
    [ActionFilterController]
    [Route("scapi/[controller]")]
    [ApiController]
    public class SCV1Controller : ControllerBase
    {
        /// <summary>
        /// Returns summary of this API
        /// </summary>
        /// <returns></returns>
        [HttpGet(Order = 1)] // after Get(id): one path segment matched both, and the ambiguous match was a 500
        public IEnumerable<string> Get()
        {
            return new string[] { "Smart", "Contracts", "API" };
        }

        /// <summary>
        /// Another test command. An unknown command (or action name) is a 404.
        /// </summary>
        /// <returns></returns>
        [HttpGet("{id}")]
        public IActionResult Get(string id)
        {
            //use Id to get specific commands
            var command = id.ToLower();
            switch (command)
            {
                //This is initial example. Returns Genesis block in JSON format.
                case "getSCData":
                    //Do something later
                    break;
            }

            return NotFound();
        }

        /// <summary>
        /// You can pass your json payload here and the system will return it to ensure its formatted correct.
        /// </summary>
        /// <param name="jsonData"></param>
        /// <returns></returns>
        [HttpPost("SCPassTest")]
        public object SCPassTest([FromBody] object jsonData)
        {
            var output = jsonData;

            return output;
        }

        /// <summary>
        /// You can pass your json payload here and the system will return it to ensure it deserializes correctly. If it does returns it back serialized.
        /// </summary>
        /// <returns></returns>
        [HttpPost("SCPassDesTest")]
        public string SCPassDesTest([FromBody] object jsonData)
        {
            var output = jsonData.ToString();
            try
            {
                var scMain = JsonConvert.DeserializeObject<SmartContractMain>(jsonData.ToString());

                var json = JsonConvert.SerializeObject(scMain);

                output = json;
            }
            catch (Exception ex)
            {
                output = $"Error - {ApiErrorText.For(ex)}. Please Try Again.";
            }

            return output;
        }

        /// <summary>
        /// returns the owner of a smart contract **deprecated
        /// </summary>
        /// <param name="scUID"></param>
        /// <returns></returns>
        [HttpGet("GetCurrentSCOwner/{scUID}")]
        public async Task<string> GetCurrentSCOwner(string scUID)
        {
            var output = "";

            var scState = SmartContractStateTrei.GetSmartContractState(scUID);

            output = JsonConvert.SerializeObject(scState);

            return output;
        }

        /// <summary>
        /// Allows you to search or dump out all smart contracts associated to your wallet
        /// </summary>
        /// <param name="pageNumber"></param>
        /// <param name="search"></param>
        /// <returns></returns>
        [HttpGet]
        [Route("GetAllSmartContracts/{pageNumber}")]
        [Route("GetAllSmartContracts/{pageNumber}/{**search}")]
        public async Task<string> GetAllSmartContracts(int pageNumber = 1, string? search = "")
        {
            var output = "";
            Stopwatch stopwatch3 = Stopwatch.StartNew();
            try
            {
                List<SmartContractMain> scs = new List<SmartContractMain>();
                List<SmartContractMain> scMainList = new List<SmartContractMain>();
                List<SmartContractHolding> scStateMainList = new List<SmartContractHolding>();
                ConcurrentBag<SmartContractHolding> scStateMainBag = new ConcurrentBag<SmartContractHolding>();

                if (search != "" && search != "~")
                {
                    if (search != null)
                    {
                        var result = await NFTSearchUtility.Search(search);
                        if (result != null)
                        {
                            scs = result;
                        }
                    }
                }
                else
                {
                    scs = SmartContractMain.SmartContractData.GetCopySummaries(); // ids only: the results are read from the state
                }

                var accounts = AccountData.GetAccounts().FindAll().ToList();

                foreach (var sc in scs)
                {
                    var scState = SmartContractStateTrei.GetSmartContractHolding(sc.SmartContractUID);
                    if (scState != null)
                    {
                        var exist = accounts.Exists(x => x.Address == scState.OwnerAddress || x.Address == scState.NextOwner);
                        var rExist = ReserveAccount.GetReserveAccountSingle(scState.OwnerAddress) != null ? true : false;
                        if (!rExist)
                        {
                            if (scState.NextOwner != null)
                                rExist = ReserveAccount.GetReserveAccountSingle(scState.NextOwner) != null ? true : false;
                        }
                        if (rExist)
                            rExist = scState.NextOwner != null ? ReserveAccount.GetReserveAccountSingle(scState.NextOwner) != null ? true : false : true;

                        if ((exist || rExist))
                            scStateMainBag.Add(scState);
                    }
                }

                scStateMainList = scStateMainBag.ToList();

                var scStateCount = scStateMainList.Count();

                scStateMainList = PageOf(scStateMainList, pageNumber);

                if (scStateMainList.Count > 0)
                {
                    foreach (var scState in scStateMainList)
                    {
                        var scMain = ReadForList(scState, out _);
                        scMain.SmartContractUID = scState.SmartContractUID; // the chain's id, which the code need not give
                        var scMainRec = scs.Where(x => x.SmartContractUID == scMain.SmartContractUID).FirstOrDefault();

                        scMain.Id = scMainRec != null ? scMainRec.Id : 0;
                        scMainList.Add(scMain);
                    }
                    if (scMainList.Count() > 0)
                    {
                        var orderedMainList = scMainList.OrderByDescending(x => x.Id).ToList();
                        var json = JsonConvert.SerializeObject(new { Count = scStateCount, Results = orderedMainList });
                        output = json;
                    }
                }
                else
                {
                    output = JsonConvert.SerializeObject(new { Count = 0, Results = scMainList }); ;
                }
            }
            catch (Exception ex)
            {
                output = JsonConvert.SerializeObject(new { Count = 0, Results = "null" }); ;
            }

            return output;
        }

        /// <summary>The ids of the wallet's vault records and V1 records, ids only (no record is built).</summary>
        internal static HashSet<string> VaultRecordIds()
        {
            var ids = new HashSet<string>(StringComparer.Ordinal);
            ids.UnionWith(VerifiedXCore.Bitcoin.Models.VBTCContractV2.ContractUids());
            if (VerifiedXCore.Bitcoin.Models.TokenizedBitcoin.GetDb() is { } v1)
                ids.UnionWith(VerifiedXCore.Bitcoin.Models.VBTCContractV2.UidsIn(v1));
            return ids;
        }

        /// <summary>
        /// Whether a copy that names no vault feature is a vault's all the same, which the NFT list leaves out: a copy an ownership
        /// transfer left without its features, or one kept without texts. What the wallet already holds answers first (its
        /// vault record or V1 record, or the chain's watch of the vault). Only for a copy kept without texts is the chain's contract
        /// asked, once for each change of the contract: the answer is noted on the copy, so a wallet that was sent any number of them does not
        /// run their code at each request. Code that fails is no vault's, and that is noted for a while; not where the fault may be this node's
        /// own. Below Globals.PathAuditRulesHeight, where more code counts as a vault's than from it on, no answer is noted or taken from a
        /// note: it would outlast the rule. (Asked again before it is noted: the tip can fall below that height while the code is asked.)
        /// </summary>
        internal static bool NamesNoFeatureButIsAVault(SmartContractMain copy, SmartContractHolding scState, Lazy<HashSet<string>> recordIds)
        {
            var uid = scState.SmartContractUID;
            if (!copy.TextsOnChain && copy.Features is { Count: > 0 }) return false; // its features say what it is
            // recordIds: the ids of the wallet's vault and V1 records (VaultRecordIds), read once a request.
            if (recordIds.Value.Contains(uid) || VerifiedXCore.Bitcoin.Attestation.BtcAttestBalance.IsAttestedVault(uid))
                return true;
            if (!copy.TextsOnChain) return false;
            static bool RuleStands() => VerifiedXCore.Bitcoin.Services.VBTCService.RuleHeight >= Globals.PathAuditRulesHeight;
            var ruleStands = RuleStands();
            if (ruleStands && SmartContractMain.SmartContractData.NotedVault(copy, scState) is { } known) return known;
            var code = SmartContractStateTrei.GetSmartContractHeader(uid)?.CodeOnly();
            bool failedV1 = false, mayPassV1 = false;
            var vault = VerifiedXCore.Bitcoin.Services.VBTCService.IsVbtcV2Contract(code, out var failedV2, out var mayPassV2)
                || VerifiedXCore.Bitcoin.Services.VBTCService.IsVbtcV1Contract(code, out failedV1, out mayPassV1);
            if (ruleStands && code != null && !mayPassV2 && !mayPassV1 && RuleStands())
                SmartContractMain.SmartContractData.NoteVault(copy.Id, scState, vault,
                    forAWhile: failedV2 || failedV1 || VerifiedXCore.Services.LedgerIntegrityRules.CanAnswerOtherwiseLater(code.ContractData));
            return vault;
        }

        /// <summary>
        /// Allows you to search or dump out all smart contracts associated to your wallet
        /// </summary>
        /// <param name="pageNumber"></param>
        /// <param name="excludeToken"></param>
        /// <param name="tokensOnly"></param>
        /// <param name="search"></param>
        /// <returns></returns>
        [HttpGet]
        // excludeToken is a bool: GetAllSmartContracts/{pageNumber}/{search} is the search overload above, not a failed bool binding
        [Route("GetAllSmartContracts/{pageNumber}/{excludeToken:bool?}")]
        [Route("GetAllSmartContracts/{pageNumber}/{excludeToken:bool?}/{tokensOnly?}")]
        [Route("GetAllSmartContracts/{pageNumber}/{excludeToken:bool?}/{tokensOnly?}/{**search}")]
        public async Task<string> GetAllSmartContracts(int pageNumber = 1, bool? excludeToken = false, bool? tokensOnly = false, string? search = "")
        {
            var output = "";
            Stopwatch stopwatch3 = Stopwatch.StartNew();
            try
            {
                List<SmartContractMain> scs = new List<SmartContractMain>();
                List<SmartContractMain> scMainList = new List<SmartContractMain>();
                List<SmartContractHolding> scStateMainList = new List<SmartContractHolding>();
                ConcurrentBag<SmartContractHolding> scStateMainBag = new ConcurrentBag<SmartContractHolding>();

                if (search != "" && search != "~")
                {
                    if (search != null)
                    {
                        var result = await NFTSearchUtility.Search(search);
                        if (result != null)
                        {
                            scs = result;
                        }
                    }
                }
                else
                {
                    //LiteDB.LiteException: 'Any/All requires simple parameter on left side. Eg: `
                    //x => x.Phones.Select(p => p.Number).Any(n => n > 5)`'
                    // Ids only: the results are read from the state.
                    scs = SmartContractMain.SmartContractData.GetCopySummaries(x => x.Features == null ||
                        !x.Features.Where(y => y != null && (y.FeatureName == FeatureName.Tokenization || y.FeatureName == FeatureName.TokenizationV2)).Any());
                }

                var accounts = AccountData.GetAccounts().FindAll().ToList();
                var recordIds = new Lazy<HashSet<string>>(VaultRecordIds); // once a request, when first needed

                foreach (var sc in scs)
                {
                    if (VerifiedXCore.Trillium.ContractRequestReads.CallerGone) throw new OperationCanceledException(); // as in ReadForList
                    var scState = SmartContractStateTrei.GetSmartContractHolding(sc.SmartContractUID);
                    if (scState != null)
                    {
                        var exist = accounts.Exists(x => x.Address == scState.OwnerAddress || x.Address == scState.NextOwner);
                        var rExist = ReserveAccount.GetReserveAccountSingle(scState.OwnerAddress) != null ? true : false;
                        if (!rExist)
                        {
                            if (scState.NextOwner != null)
                                rExist = ReserveAccount.GetReserveAccountSingle(scState.NextOwner) != null ? true : false;
                        }
                        if (rExist)
                            rExist = scState.NextOwner != null ? ReserveAccount.GetReserveAccountSingle(scState.NextOwner) != null ? true : false : true;
                        if (!(exist || rExist) || NamesNoFeatureButIsAVault(sc, scState, recordIds))
                            continue;

                        var isToken = scState.IsToken != null ? scState.IsToken.Value : false;

                        if(!tokensOnly.Value)
                        {
                            if (excludeToken.Value)
                            {
                                if (!isToken && (exist || rExist))
                                    scStateMainBag.Add(scState);
                            }
                            else
                            {
                                if ((exist || rExist))
                                    scStateMainBag.Add(scState);
                            }
                        }
                        else
                        {
                            if (isToken && (exist || rExist))
                                scStateMainBag.Add(scState);
                        }
                    }
                }

                scStateMainList = scStateMainBag.ToList();

                var scStateCount = scStateMainList.Count();

                scStateMainList = PageOf(scStateMainList, pageNumber);

                if (scStateMainList.Count > 0)
                {
                    foreach (var scState in scStateMainList)
                    {
                        var scMain = ReadForList(scState, out _);
                        scMain.SmartContractUID = scState.SmartContractUID; // the chain's id, which the code need not give
                        var scMainRec = scs.Where(x => x.SmartContractUID == scMain.SmartContractUID).FirstOrDefault();

                        scMain.Id = scMainRec != null ? scMainRec.Id : 0;
                        scMainList.Add(scMain);
                    }
                    if (scMainList.Count() > 0)
                    {
                        var orderedMainList = scMainList.OrderByDescending(x => x.Id).ToList();
                        var json = JsonConvert.SerializeObject(new { Count = scStateCount, Results = orderedMainList });
                        output = json;
                    }
                }
                else
                {
                    output = JsonConvert.SerializeObject(new { Count = 0, Results = scMainList }); ;
                }
            }
            catch (Exception ex)
            {
                output = JsonConvert.SerializeObject(new { Count = 0, Results = "null" }); ;
            }

            return output;
        }

        /// <summary>
        /// Allows you to search or dump out minted smart contracts associated to your wallet
        /// </summary>
        /// <param name="pageNumber"></param>
        /// <param name="search"></param>
        /// <returns></returns>
        [HttpGet]
        [Route("GetMintedSmartContracts/{pageNumber}")]
        [Route("GetMintedSmartContracts/{pageNumber}/{**search}")]
        public async Task<string> GetMintedSmartContracts(int pageNumber = 1, string? search = "")
        {
            var output = "";
            try
            {
                List<SmartContractMain> scs = new List<SmartContractMain>();
                List<SmartContractMain> scMainList = new List<SmartContractMain>();
                var resultCollection = new ConcurrentBag<(SmartContractMain Copy, SmartContractHolding State)>();

                if (search != "" && search != "~")
                {
                    if (search != null)
                    {
                        var result = await NFTSearchUtility.Search(search, true);
                        if (result != null)
                        {
                            scs = result;
                        }
                    }
                }
                else
                {
                    // Ids only: the results are read from the state.
                    scs = SmartContractMain.SmartContractData.GetCopySummaries(x => x.IsMinter == true
                        && x.Features != null && x.Features.Any(y => y != null && y.FeatureName == FeatureName.Evolving));
                }


                foreach (var sc in scs)
                {
                    if (SmartContractStateTrei.GetSmartContractHolding(sc.SmartContractUID) is { } scState && !EvolvesByItself(sc, scState))
                        resultCollection.Add((sc, scState));
                }

                var minted = resultCollection.ToList();
                var before = minted.Count - From(minted, pageNumber).Count(); // the contracts of the pages before this one

                while (scMainList.Count < PageSize && before + scMainList.Count < minted.Count)
                {
                    var (copy, scState) = minted[before + scMainList.Count];
                    var scMain = ReadForList(scState, out var asked);
                    // Changed since it was picked, or its code says another thing now than when it was asked: it leaves the list, and the
                    // one after it takes its place.
                    if (scMain.Features == null || asked.IsDynamic == true)
                    {
                        SmartContractMain.SmartContractData.NotePhases(copy.Id, scState, asked.Code, true);
                        minted.RemoveAt(before + scMainList.Count);
                        continue;
                    }
                    scMain.SmartContractUID = scState.SmartContractUID; // the chain's id, which the code need not give
                    scMain.Id = copy.Id;
                    scMainList.Add(scMain);
                }

                var count = scMainList.Count > 0 ? minted.Count : 0;
                output = JsonConvert.SerializeObject(new { Count = count, Results = scMainList.OrderByDescending(x => x.Id).ToList() });
            }
            catch (Exception ex)
            {
                var json = JsonConvert.SerializeObject(new { Count = 0, Results = "null" });
                output = json;
            }


            return output;
        }

        /// <summary>
        /// Whether a contract the wallet minted evolves by itself, or names no feature any more: the minted list leaves it out. As noted on the
        /// wallet's copy, if the contract was not changed since. Otherwise its code in state is asked, and the answer noted: once for each change,
        /// whoever made it (its owner, the one who minted it too, can write other code over it), and again after a while where the code can
        /// answer otherwise with none (SmartContractMain.PhasesAskedTime). Code that cannot be read is listed, and that
        /// is noted too; a read this node failed itself is not, and asked again.
        /// </summary>
        private static bool EvolvesByItself(SmartContractMain copy, SmartContractHolding scState)
        {
            if (SmartContractMain.SmartContractData.NotedPhases(copy, scState) is { } known) return known;
            var evolves = ReadForList(scState, out var asked).Features == null || asked.IsDynamic == true;
            if (asked.IsDynamic != null) SmartContractMain.SmartContractData.NotePhases(copy.Id, scState, asked.Code, evolves);
            return evolves;
        }

        /// <summary>The nine of a list's entries that are its page <paramref name="pageNumber"/>, none when it has no such page.</summary>
        private static List<T> PageOf<T>(List<T> entries, int pageNumber) => From(entries, pageNumber).Take(PageSize).ToList();

        /// <summary>A list's entries from its page <paramref name="pageNumber"/> on, none when it has no such page.</summary>
        private static IEnumerable<T> From<T>(List<T> entries, int pageNumber) =>
            pageNumber < 1 ? Enumerable.Empty<T>() : entries.Skip((int)Math.Min((pageNumber - 1L) * PageSize, entries.Count));

        private const int PageSize = 9;

        /// <summary>
        /// A contract in state as the wallet's lists show it. One whose code cannot be read is listed by its id, with a note, and
        /// does not cost the list the others. Its entry has every field a readable one has: a wallet that misses one can drop the
        /// whole list. The note is this node's own; why a read failed can repeat a text the code made. Texts that are more than an entry
        /// gives are cut here (<see cref="ContractListEntry"/>), so no list holds them while it reads the others.
        /// <paramref name="asked"/>: the code that was read, and whether the contract evolves by itself. That is asked of the contract as read: the
        /// phases that tell it can be among what is cut. False for code that cannot be read, null where this node failed to read it (its disk, its memory).
        /// </summary>
        private static SmartContractMain ReadForList(SmartContractHolding scState, out (bool? IsDynamic, string? Code) asked)
        {
            asked = (false, null);
            if (VerifiedXCore.Trillium.ContractRequestReads.CallerGone) throw new OperationCanceledException(); // ends the list: nobody waits for it
            var header = SmartContractStateTrei.GetSmartContractHeader(scState.SmartContractUID); // read here, for the page: one at a time
            asked.Code = header?.ContractData;
            try
            {
                var scMain = SmartContractMain.ReadStored(scState.SmartContractUID, header?.ContractData!);
                var evolves = scMain.Features?.FirstOrDefault(x => x.FeatureName == FeatureName.Evolving)?.FeatureFeatures is List<EvolvingFeature> phases
                    && phases.Any(x => x.IsDynamic);
                TokenIconFormat.BlankUndrawableIcons(scMain);
                ContractListEntry.Fit(scMain);
                asked.IsDynamic = evolves;
                return scMain;
            }
            catch (Exception ex)
            {
                if (header == null || VerifiedXCore.Services.LedgerIntegrityRules.TextFaultIsThisNodes(ex, header.ContractData)) asked.IsDynamic = null;
                return new SmartContractMain
                {
                    SmartContractUID = scState.SmartContractUID,
                    Name = "Unreadable contract",
                    Description = "This contract's code could not be read.",
                    MinterAddress = header?.MinterAddress ?? "",
                    MinterName = "",
                    SmartContractAsset = SmartContractAsset.GetSmartContractAsset("", "", "Asset Folder", "", 0),
                    IsPublished = true,
                    IsToken = scState.IsToken == true,
                    SCVersion = 0,
                    Features = new List<SmartContractFeatures>(),
                };
            }
        }

        /// <summary>
        /// Shows a single smart contract with the provided id
        /// </summary>
        /// <param name="id"></param>
        /// <returns></returns>
        [HttpGet("GetSingleSmartContract/{id}")]
        public async Task<string> GetSingleSmartContract(string id)
        {
            var output = "";
            try
            {
                var sc = SmartContractMain.SmartContractData.GetSmartContract(id);

                if (sc == null)
                    return "null";

                // A copy that keeps no texts: the contract and its code as the chain's code reads, shown as a whole copy is.
                if (sc.TextsOnChain && SmartContractStateTrei.GetSmartContractHeader(id) is { } stubState)
                {
                    var read = SmartContractMain.ReadStored(stubState.SmartContractUID, stubState.ContractData);
                    read.SmartContractUID = stubState.SmartContractUID;
                    read.Id = sc.Id;
                    sc = read;
                }

                // Before the code is written from it, so neither the contract nor its code carries an icon a wallet may not draw.
                TokenIconFormat.BlankUndrawableIcons(sc);
                var result = await SmartContractReaderService.ReadSmartContract(sc);

                var scMain = result.Item2;
                var scCode = result.Item1;

                var bytes = Encoding.Unicode.GetBytes(scCode);
                var scBase64 = bytes.ToCompress().ToBase64();
                var scMainUpdated = SmartContractMain.GenerateSmartContractInMemory(scBase64);
                if (scMainUpdated.Features != null)
                {
                    var featuresList = scMainUpdated.Features.Where(x => x.FeatureName == FeatureName.Evolving).FirstOrDefault();
                    int currentState = 0;
                    if (featuresList != null)
                    {
                        var evoFeatureList = (List<EvolvingFeature>)featuresList.FeatureFeatures;
                        var currentStage = evoFeatureList.Where(x => x.IsCurrentState == true).FirstOrDefault();
                        if (currentStage != null)
                        {
                            currentState = currentStage.EvolutionState;
                        }
                    }

                    var scMainFeatures = scMain.Features.Where(x => x.FeatureName == FeatureName.Evolving).FirstOrDefault();

                    if (scMainFeatures != null)
                    {
                        var scMainFeaturesList = (List<EvolvingFeature>)scMainFeatures.FeatureFeatures;
                        var evoStage = scMainFeaturesList.Where(x => x.EvolutionState == currentState).FirstOrDefault();
                        if (evoStage != null)
                        {
                            evoStage.IsCurrentState = true;
                            var stageList = scMainFeaturesList.Where(x => x.EvolutionState != currentState).ToList();
                            stageList.ForEach(x => { x.IsCurrentState = false; });
                        }
                    }
                }

                scMainUpdated.Id = sc.Id;
                var currentOwner = "";
                var scState = SmartContractStateTrei.GetSmartContractState(scMain.SmartContractUID);
                if (scState != null)
                {
                    currentOwner = scState.OwnerAddress;
                }

                var scInfo = new[]
                {
                new { SmartContract = scMain, SmartContractCode = scCode, CurrentOwner = currentOwner}
            };

                if (sc != null)
                {
                    var json = JsonConvert.SerializeObject(scInfo);
                    output = json;
                }
                else
                {
                    output = "null";
                }
            }
            catch (Exception ex)
            {
                output = ApiErrorText.For(ex);
            }

            return output;
        }

        /// <summary>
        /// Returns a list of scUIDS owned by an address
        /// </summary>
        /// <param name="address"></param>
        /// <returns></returns>
        [HttpGet("GetSmartContractsByAddress/{address}")]
        public async Task<string> GetSmartContractsByAddress(string address)
        {
            string output = "";
            List<string> scUIDList = new List<string>();
            var scList = SmartContractStateTrei.GetSmartContractsOwnedByAddress(address);

            if (scList != null)
            {
                foreach (var sc in scList)
                {
                    scUIDList.Add(sc.SmartContractUID);
                }
                output = JsonConvert.SerializeObject(new { Success = true, Message = $"Smart Contracts Found", SCUIDList = scUIDList }, Formatting.Indented);
            }
            else
            {
                output = JsonConvert.SerializeObject(new { Success = false, Message = $"No Smart Contracts Found", SCUIDList = scUIDList }, Formatting.Indented);
            }

            return output;

        }

        /// <summary>
        /// GetSmartContractsState
        /// </summary>
        /// <param name="address"></param>
        /// <returns></returns>
        [HttpGet("GetSmartContractsState/{**scUID}")]
        public async Task<string> GetSmartContractsState(string scUID)
        {
            string output = "";
            var scState = SmartContractStateTrei.GetSmartContractState(scUID);

            if (scState != null)
            {
                output = JsonConvert.SerializeObject(new { Success = true, Message = $"Smart Contracts Found", SCState = scState }, Formatting.Indented);
            }
            else
            {
                output = JsonConvert.SerializeObject(new { Success = false, Message = $"No Smart Contracts Found" }, Formatting.Indented);
            }

            return output;

        }

        /// <summary>
        /// Returns the locator beacon information for a smart contract assets.
        /// </summary>
        /// <param name="scUID"></param>
        /// <returns></returns>
        [HttpGet("GetLastKnownLocators/{scUID}")]
        public async Task<string> GetLastKnownLocators(string scUID)
        {
            string output = "";

            var scState = SmartContractStateTrei.GetSmartContractState(scUID);

            if (scState != null)
            {
                output = JsonConvert.SerializeObject(new { Result = "Success", Message = $"Locators Found.", Locators = scState.Locators });
            }
            else
            {
                output = JsonConvert.SerializeObject(new { Result = "Fail", Message = $"Locators Not Found." });
            }

            return output;

        }

        /// <summary>
        /// Lets you associate an asset to an NFT repo in the event media is lost or damage. MD5 must match.
        /// </summary>
        /// <param name="scUID"></param>
        /// <param name="assetPath"></param>
        /// <returns></returns>
        [HttpGet("AssociateNFTAsset/{scUID}/{**assetPath}")]
        public async Task<string> AssociateNFTAsset(string scUID, string assetPath)
        {
            string output = "";

            try
            {
                assetPath = assetPath.Replace("%2F", "/");
                string fileName = Path.GetFileName(assetPath);
                string incFileMD5 = assetPath.ToMD5();
                string scMD5List = "";
                Dictionary<string, string> assetMD5Dict = new Dictionary<string, string>();

                var scStateTrei = SmartContractStateTrei.GetSCST();
                if (scStateTrei != null)
                {
                    var scState = scStateTrei.FindOne(x => x.SmartContractUID == scUID);
                    if (scState != null)
                    {
                        scMD5List = scState.MD5List != null ? scState.MD5List : "";
                    }
                    else
                    {
                        output = JsonConvert.SerializeObject(new { Result = "Fail", Message = $"Could not find record of NFT on chain." });
                        return output;
                    }
                }

                if (!string.IsNullOrWhiteSpace(scMD5List))
                {
                    var scAssetList = scMD5List.Split("<>").ToList();
                    foreach (var scAsset in scAssetList)
                    {
                        var recSplit = scAsset.Split("::");

                        assetMD5Dict.Add(recSplit[0], recSplit[1]);
                    }
                }
                else
                {
                    output = JsonConvert.SerializeObject(new { Result = "Fail", Message = $"MD5 List was not found. Cannot verify integrity of asset media." });
                    return output;
                }

                var keyCheck = assetMD5Dict.ContainsKey(fileName);
                if (keyCheck)
                {
                    var chainMD5 = assetMD5Dict[fileName];
                    if (chainMD5 == incFileMD5)
                    {
                        //import
                        var result = NFTAssetFileUtility.MoveAsset(assetPath, fileName, scUID);
                        if (result == true)
                            output = JsonConvert.SerializeObject(new { Result = "Success", Message = $"Media associated with NFT." });
                        else
                            output = JsonConvert.SerializeObject(new { Result = "Fail", Message = $"Failed to move media. Please ensure file is not open anywhere." });
                        return output;
                    }
                    else
                    {
                        output = JsonConvert.SerializeObject(new { Result = "Fail", Message = $"Incoming media did not match the MD5 on chain." });
                        return output;
                    }
                }
                else
                {
                    output = JsonConvert.SerializeObject(new { Result = "Fail", Message = $"File was not found in on-chain list. Please ensure file name has been altered." });
                    return output;
                }
            }
            catch (Exception ex)
            {
                output = JsonConvert.SerializeObject(new { Result = "Fail", Message = $"Unknown error occured. Error {ApiErrorText.For(ex)}" });
                return output;
            }

        }

        /// <summary>
        /// Creates the smart contract SEN for minting.
        /// </summary>
        /// <param name="jsonData"></param>
        /// <remarks>
        /// Sample request:
        ///     POST /CreateSmartContract
        ///     {
        ///     "Id":0,
        ///     "Name":"Trillium NFT",
        ///     "Description":"The First NFT From Trillium for VFX",
        ///     "MinterName":"The Minter",
        ///     "MinterAddress":"xMpa8DxDLdC9SQPcAFBc2vqwyPsoFtrWyC",
        ///     "SmartContractAsset":
        ///     {
        ///         "AssetId":"00000000-0000-0000-0000-000000000000",
        ///         "Name":"13.png",
        ///         "Location":"D:\\13.png",
        ///         "AssetAuthorName":"Author Man",
        ///         "Extension":".png",
        ///         "FileSize":1129
        ///     },
        ///     "IsPublic":false,
        ///     "SmartContractUID":null,
        ///     "IsMinter":false,
        ///     "IsPublished":false,
        ///     "Features":null
        ///     }
        /// </remarks>
        /// <returns></returns>
        [HttpPost("CreateSmartContract")]
        public async Task<string> CreateSmartContract([FromBody] object jsonData)
        {
            var output = "";

            try
            {
                SmartContractReturnData scReturnData = new SmartContractReturnData();
                var scMain = JsonConvert.DeserializeObject<SmartContractMain>(jsonData.ToString());

                if (scMain != null)
                {
                    SCLogUtility.Log($"Creating Smart Contract: {scMain.SmartContractUID}", "SCV1Controller.CreateSmartContract([FromBody] object jsonData)");
                }
                else
                {
                    SCLogUtility.Log($"scMain is null", "SCV1Controller.CreateSmartContract([FromBody] object jsonData) - Line 190");
                    throw new Exception("Smart Contract was null.");
                }
                try
                {
                    var featureList = scMain.Features;

                    if (featureList?.Count() > 0)
                    {
                        var royalty = featureList.Where(x => x.FeatureName == FeatureName.Royalty).FirstOrDefault();
                        if (royalty != null)
                        {
                            var royaltyFeatures = ((JObject)royalty.FeatureFeatures).ToObject<RoyaltyFeature>();
                            if (royaltyFeatures != null)
                            {
                                if (royaltyFeatures.RoyaltyType == RoyaltyType.Flat)
                                {
                                    throw new Exception("Flat rates may no longer be used.");
                                }
                                if (royaltyFeatures.RoyaltyAmount >= 1.0M)
                                {
                                    throw new Exception("Royalty cannot be over 1. Must be .99 or less.");
                                }
                            }
                        }
                    }

                    scMain.SCVersion = Globals.SCVersion;

                    var result = await SmartContractWriterService.WriteSmartContract(scMain);
                    scReturnData.Success = true;
                    scReturnData.SmartContractCode = result.Item1;
                    scReturnData.SmartContractMain = result.Item2;

                    var txData = "";

                    if (result.Item1 != null)
                    {
                        var bytes = Encoding.Unicode.GetBytes(result.Item1);
                        var scBase64 = bytes.ToCompress().ToBase64();
                        var function = result.Item3 ? "TokenDeploy()" : "Mint()";
                        var newSCInfo = new[]
                        {
                            new { Function = function, ContractUID = scMain.SmartContractUID, Data = scBase64}
                        };

                        txData = JsonConvert.SerializeObject(newSCInfo);
                    }

                    var nTx = new Transaction
                    {
                        Timestamp = TimeUtil.GetTime(),
                        FromAddress = scReturnData.SmartContractMain.MinterAddress,
                        ToAddress = scReturnData.SmartContractMain.MinterAddress,
                        Amount = 0.0M,
                        Fee = 0,
                        Nonce = AccountStateTrei.GetNextNonce(scMain.MinterAddress),
                        TransactionType = !result.Item3 ? TransactionType.NFT_MINT : TransactionType.FTKN_MINT,
                        Data = txData
                    };

                    //Calculate fee for tx.
                    nTx.Fee = FeeCalcService.CalculateTXFee(nTx);

                    nTx.Build();

                    var checkSize = await TransactionValidatorService.VerifyTXSize(nTx);

                    if(!checkSize)
                        throw new Exception("Image is too large for token image. Must be 25kb or less.");

                    SmartContractMain.SmartContractData.SaveSmartContract(result.Item2, result.Item1);

                    var scInfo = new[]
                    {
                    new {Success = true, SmartContract = result.Item2, SmartContractCode = result.Item1, Transaction = nTx}
                    };
                    var json = JsonConvert.SerializeObject(scInfo, Formatting.Indented);
                    output = json;
                    SCLogUtility.Log($"Smart Contract Creation Success: {scMain.SmartContractUID}", "SCV1Controller.CreateSmartContract([FromBody] object jsonData)");
                }
                catch (Exception ex)
                {
                    SCLogUtility.Log($"Failed to create TX for Smartcontract. Error: {ex.ToString()}", "SCV1Controller.CreateSmartContract([FromBody] object jsonData) - Line 231 catch");
                    scReturnData.Success = false;
                    scReturnData.SmartContractCode = "Failure";
                    scReturnData.SmartContractMain = scMain;

                    var scInfo = new[]
                    {
                    new {Success = false, SmartContract = scReturnData.SmartContractCode, SmartContractCode = scReturnData.SmartContractMain}
                    };
                    var json = JsonConvert.SerializeObject(scInfo, Formatting.Indented);
                    output = json;
                }

            }
            catch (Exception ex)
            {
                SCLogUtility.Log($"Failed to create smart contract. Error Message: {ex.ToString()}", "SCV1Controller.CreateSmartContract([FromBody] object jsonData) - Line 247 catch");
                output = $"Error - {ApiErrorText.For(ex)}. Please Try Again...";
            }


            return output;
        }

        /// <summary>
        /// Mints the contract onto the network created from /CreateSmartContract
        /// </summary>
        /// <param name="id"></param>
        /// <returns></returns>
        [HttpGet("MintSmartContract/{id}")]
        public async Task<string> MintSmartContract(string id)
        {
            var output = "";

            var scMain = SmartContractMain.SmartContractData.GetSmartContract(id);

            if (scMain.IsPublished == true)
            {
                output = "This NFT has already been published";
                SCLogUtility.Log($"This NFT has already been published", "SCV1Controller.MintSmartContract(string id)");
            }
            else
            {
                string? notSent = null;
                var scTx = await SmartContractService.MintSmartContractTx(scMain, onNotSent: why => notSent = why);
                if (notSent != null)
                {
                    output = notSent;
                }
                else if (scTx == null)
                {
                    output = "Failed to publish smart contract: " + scMain.Name + ". Id: " + id;
                    SCLogUtility.Log($"Failed to publish smart contract: {scMain.SmartContractUID}", "SCV1Controller.MintSmartContract(string id)");
                }
                else
                {
                    // Said in the text itself: a plain answer has no fields to say it in.
                    output = NotRelayedAnswer.Or(scTx.Hash, "Smart contract has been published to mempool");
                    SCLogUtility.Log($"Smart contract has been published to mempool : {scMain.SmartContractUID}", "SCV1Controller.MintSmartContract(string id)");
                }
            }


            return output;
        }
        
        /// <summary>
        /// Creates a transaction to send a desired NFT from one wallet to another
        /// </summary>
        /// <param name="id"></param>
        /// <param name="toAddress"></param>
        /// <param name="backupURL"></param>
        /// <returns></returns>
        [HttpGet]
        [Route("TransferNFT/{id}/{toAddress}")]
        [Route("TransferNFT/{id}/{toAddress}/{**backupURL}")]
        public async Task<string> TransferNFT(string id, string toAddress, string? backupURL = "")
        {
            var output = "";
            try
            {
                var sc = SmartContractMain.SmartContractData.GetSmartContract(id);
                if (sc != null)
                {
                    if (sc.IsPublished == true)
                    {
                        //Get beacons here!
                        //This will eventually need to be a chosen parameter someone chooses.                         
                        if (!Globals.Beacons.Any())
                        {
                            output = JsonConvert.SerializeObject(new { Result = "Fail", Message = "You do not have any beacons stored." });
                            SCLogUtility.Log("Error - You do not have any beacons stored.", "SCV1Controller.TransferNFT()");
                            return output;
                        }
                        else
                        {
                            if(!Globals.Beacon.Values.Where(x => x.IsConnected).Any())
                            {
                                var beaconConnectionResult = await BeaconUtility.EstablishBeaconConnection(true, false);
                                if(!beaconConnectionResult)
                                {
                                    output = JsonConvert.SerializeObject(new { Result = "Fail", Message = "You failed to connect to any beacons." });
                                    SCLogUtility.Log("Error - You failed to connect to any beacons.", "SCV1Controller.TransferNFT()");
                                    return output;
                                }
                            }
                            var connectedBeacon = Globals.Beacon.Values.Where(x => x.IsConnected).FirstOrDefault();
                            if(connectedBeacon == null)
                            {
                                output = JsonConvert.SerializeObject(new { Result = "Fail", Message = "You have lost connection to beacons. Please attempt to resend." });
                                SCLogUtility.Log("Error - You have lost connection to beacons. Please attempt to resend.", "SCV1Controller.TransferNFT()");
                                return output;
                            }
                            toAddress = toAddress.Replace(" ", "").ToAddressNormalize();
                            var localAddress = AccountData.GetSingleAccount(toAddress);

                            var assets = await NFTAssetFileUtility.GetAssetListFromSmartContract(sc);
                            var md5List = await MD5Utility.GetMD5FromSmartContract(sc);

                            SCLogUtility.Log($"Sending the following assets for upload: {md5List}", "SCV1Controller.TransferNFT()");

                            bool result = false;
                            if (localAddress == null)
                            {
                                result = await P2PClient.BeaconUploadRequest(connectedBeacon, assets, sc.SmartContractUID, toAddress, md5List).WaitAsync(new TimeSpan(0,0,10));
                                SCLogUtility.Log($"NFT Beacon Upload Request Completed. SCUID: {sc.SmartContractUID}", "SCV1Controller.TransferNFT()");
                            }
                            else
                            {
                                result = true;
                            }

                            if (result == true)
                            {
                                // Nothing is uploaded for a recipient in this wallet, so no upload is queued: an
                                // item nothing completes would refuse the next transfer of this contract.
                                var aqResult = localAddress != null || AssetQueue.CreateAssetQueueItem(sc.SmartContractUID, toAddress, connectedBeacon.Beacons.BeaconLocator, md5List, assets,
                                    AssetQueue.TransferType.Upload);
                                SCLogUtility.Log($"NFT Asset Queue Items Completed. SCUID: {sc.SmartContractUID}", "SCV1Controller.TransferNFT()");

                                if (aqResult)
                                {
                                    // A recipient in this wallet already has the assets on this node, and no upload
                                    // was registered with the beacon for it, so it is sent without one: uploading
                                    // to the beacon anyway was refused (403) and terminated the transfer
                                    // (VerifiedX-Issues#365).
                                    var transferBeacon = localAddress == null ? connectedBeacon : null;
                                    var sent = await SmartContractService.SentOrUploading(uploaded =>
                                        SmartContractService.TransferSmartContract(sc, toAddress, transferBeacon, md5List, backupURL, uploaded: uploaded));
                                    output = sent is not { } done ? JsonConvert.SerializeObject(new { Result = "Success", Message = SmartContractService.StillUploadingWords, Relayed = false, RelayStatus = SmartContractService.UploadingStatus })
                                        : done.Tx is { } tx ? JsonConvert.SerializeObject(new { Result = "Success", Message = "NFT transfer transaction has been sent.", Hash = tx.Hash })
                                        : JsonConvert.SerializeObject(new { Result = "Fail", Message = done.Why });
                                    SCLogUtility.Log($"NFT Process Completed in CLI. SCUID: {sc.SmartContractUID}. Response: {output}", "SCV1Controller.TransferNFT()");
                                    return output;
                                }
                                else
                                {
                                    output = JsonConvert.SerializeObject(new { Result = "Fail", Message = "Failed to add upload to Asset Queue. Please check logs for more details." });
                                    SCLogUtility.Log($"Failed to add upload to Asset Queue - TX terminated. Data: scUID: {sc.SmartContractUID} | toAddres: {toAddress} | Locator: {connectedBeacon.Beacons.BeaconLocator} | MD5List: {md5List} | backupURL: {backupURL}", "SCV1Controller.TransferNFT()");
                                }

                            }
                            else
                            {
                                output = JsonConvert.SerializeObject(new { Result = "Fail", Message = $"Beacon upload failed. Result was : {result}" });
                                SCLogUtility.Log($"Beacon upload failed. Result was : {result}", "SCV1Controller.TransferNFT()");
                            }
                        }
                    }
                    else
                    {
                        output = JsonConvert.SerializeObject(new { Result = "Fail", Message = "Smart Contract Found, but has not been minted." }); 
                    }
                }
                else
                {
                    output = JsonConvert.SerializeObject(new { Result = "Fail", Message = "No Smart Contract Found Locally." }); 
                }
            }
            catch(Exception ex)
            {
                output = JsonConvert.SerializeObject(new { Result = "Fail", Message = $"Unknown Error Occurred. Error: {ApiErrorText.For(ex)}" });
                SCLogUtility.Log($"Unknown Error Transfering NFT. Error: {ex.ToString()}", "SCV1Controller.TransferNFT()");
            }
            
            
            return output;
        }

        /// <summary>
        /// Creates a transaction that burns the desired NFT
        /// </summary>
        /// <param name="id"></param>
        /// <returns></returns>
        [HttpGet("Burn/{id}")]
        public async Task<string> Burn(string id)
        {
            var output = "";

            var sc = SmartContractMain.SmartContractData.GetSmartContract(id);
            if (sc != null)
            {
                if (sc.IsPublished == true)
                {
                    string? notSent = null;
                    var tx = await SmartContractService.BurnSmartContract(sc, onNotSent: why => notSent = why);

                    var txJson = JsonConvert.SerializeObject(tx);
                    output = notSent ?? txJson;
                }
            }

            return output;
        }

        /// <summary>
        /// Creates a transaction to start a sale for an NFT.
        /// </summary>
        /// <param name="scUID"></param>
        /// <param name="toAddress"></param>
        /// <param name="saleAmount"></param>
        /// <param name="backupURL"></param>
        /// <returns></returns>
        [HttpGet]
        [Route("TransferSale/{scUID}/{toAddress}/{saleAmount}")]
        [Route("TransferSale/{scUID}/{toAddress}/{saleAmount}/{**backupURL}")]
        public async Task<string> TransferSale(string scUID, string toAddress, decimal saleAmount, string? backupURL = "")
        {
            var sc = SmartContractMain.SmartContractData.GetSmartContract(scUID);
            if (sc != null)
            {
                if (sc.IsPublished == true)
                {
                    var purchaseKey = RandomStringUtility.GetRandomStringOnlyLetters(10, true);
                    var scState = SmartContractStateTrei.GetSmartContractState(scUID);

                    if (scState == null)
                        return JsonConvert.SerializeObject(new { Success = false, Message = $"Could not located state information for Smart Contract: {scUID}" });

                    var localAccount = AccountData.GetSingleAccount(scState.OwnerAddress);

                    if (localAccount == null)
                        return JsonConvert.SerializeObject(new { Success = false, Message = $"Local account not found. You wallet is not the owner of this NFT." });

                    if (!Globals.Beacons.Any())
                    {
                        SCLogUtility.Log("Error - You do not have any beacons stored.", "SCV1Controller.TransferNFT()");
                        return JsonConvert.SerializeObject(new { Success = false, Message = "You do not have any beacons stored." });
                    }

                    if (!Globals.Beacon.Values.Where(x => x.IsConnected).Any())
                    {
                        var beaconConnectionResult = await BeaconUtility.EstablishBeaconConnection(true, false);
                        if (!beaconConnectionResult)
                        {
                            SCLogUtility.Log("Error - You failed to connect to any beacons.", "SCV1Controller.TransferNFT()");
                            return  JsonConvert.SerializeObject(new { Success = false, Message = "You failed to connect to any beacons." });
                        }
                    }
                    var connectedBeacon = Globals.Beacon.Values.Where(x => x.IsConnected).FirstOrDefault();
                    if (connectedBeacon == null)
                    {
                        SCLogUtility.Log("Error - You have lost connection to beacons. Please attempt to resend.", "SCV1Controller.TransferNFT()");
                        return JsonConvert.SerializeObject(new { Success = false, Message = "You have lost connection to beacons. Please attempt to resend." });
                    }

                    toAddress = toAddress.Replace(" ", "").ToAddressNormalize();
                    var localAddress = AccountData.GetSingleAccount(toAddress);

                    var assets = await NFTAssetFileUtility.GetAssetListFromSmartContract(sc);
                    var md5List = await MD5Utility.GetMD5FromSmartContract(sc);

                    var sent = await SmartContractService.SentOrUploading(uploaded => SmartContractService.StartTransferSaleSmartContractTX(sc,
                        scUID, toAddress, saleAmount, purchaseKey, connectedBeacon, md5List, backupURL, uploaded));

                    var success = sent is not { } done ? JsonConvert.SerializeObject(new { Success = true, Message = SmartContractService.StillUploadingWords, Relayed = false, RelayStatus = SmartContractService.UploadingStatus })
                        : done.Tx is { } tx ? JsonConvert.SerializeObject(new { Success = true, Message = "NFT sale transaction has been sent.", Hash = tx.Hash })
                        : JsonConvert.SerializeObject(new { Success = false, Message = done.Why });
                    SCLogUtility.Log($"NFT Process Completed in CLI. SCUID: {sc.SmartContractUID}. Response: {success}", "SCV1Controller.TransferNFT()");
                    return success;                    

                }
                else
                {
                    return JsonConvert.SerializeObject(new { Success = false, Message = $"NFT is not published." });
                }
            }
            else
            {
                return JsonConvert.SerializeObject(new { Success = false, Message = $"NFT could not be found locally." });
            }
        }

        /// <summary>
        /// Complete NFT purchase
        /// </summary>
        /// <param name="keySign"></param>
        /// <param name="scUID"></param>
        /// <returns></returns>
        [HttpGet("CompleteTransferSale/{keySign}/{**scUID}")]
        public async Task<string> CompleteTransferSale(string keySign, string scUID)
        {
            var scStateTrei = SmartContractStateTrei.GetSmartContractState(scUID);

            if (scStateTrei == null)
                return JsonConvert.SerializeObject(new { Success = false, Message = "Smart Contract was not found." });

            var nextOwner = scStateTrei.NextOwner;
            var purchaseAmount = scStateTrei.PurchaseAmount;

            if (nextOwner == null || purchaseAmount == null)
                return JsonConvert.SerializeObject(new { Success = false, Message = $"Smart contract data missing or purchase already completed. Next Owner: {nextOwner} | Purchase Amount {purchaseAmount}" });

            var localAccount = AccountData.GetSingleAccount(nextOwner);

            if (localAccount == null)
                return JsonConvert.SerializeObject(new { Success = false, Message = $"A local account with next owner address was not found. Next Owner: {nextOwner}" });

            if (localAccount.Balance <= purchaseAmount.Value)
                return JsonConvert.SerializeObject(new { Success = false, Message = $"Not enough funds to purchase NFT. Purchase Amount {purchaseAmount} | Current Balance: {localAccount.Balance}." });

            var result = await SmartContractService.CompleteTransferSaleSmartContractTX(scUID, scStateTrei.OwnerAddress, purchaseAmount.Value, keySign);

            return JsonConvert.SerializeObject(new { Success = result.Item1 == null ? false : true, Message = result.Item2, Hash = result.Item1?.Hash });
        }

        /// <summary>
        /// Cancels a sale.
        /// </summary>
        /// <param name="scUID"></param>
        /// <returns></returns>
        [HttpGet("CancelSale/{scUID}")]
        public async Task<string> CancelSale(string scUID)
        {
            var scStateTrei = SmartContractStateTrei.GetSmartContractState(scUID);
            if (scStateTrei == null)
                return JsonConvert.SerializeObject(new { Success = false, Message = "Smart Contract was not found." });

            var currentOwner = scStateTrei.OwnerAddress;

            var localAccount = AccountData.GetSingleAccount(currentOwner);

            if (localAccount == null)
                return JsonConvert.SerializeObject(new { Success = false, Message = $"A local account with owner address was not found. Owner: {currentOwner}" });

            if(!scStateTrei.IsLocked)
                return JsonConvert.SerializeObject(new { Success = false, Message = $"This NFT is not locked for a sale." });

            if (string.IsNullOrEmpty(scStateTrei.NextOwner))
                return JsonConvert.SerializeObject(new { Success = false, Message = $"There is no next owner on this NFT. Nothing to Cancel." });



            return "";
        }

        /// <summary>
        /// Creates ownership script
        /// </summary>
        /// <param name="scUID"></param>
        /// <returns></returns>
        [HttpGet("ProveOwnership/{scUID}")]
        public async Task<string> ProveOwnership(string scUID)
        {
            var output = "";

            var scState = SmartContractStateTrei.GetSmartContractState(scUID);
            if (scState == null)
                return JsonConvert.SerializeObject(new { Success = false, Message = $"Could not located state information for Smart Contract: {scUID}" });

            var localAccount = AccountData.GetSingleAccount(scState.OwnerAddress);

            if (localAccount == null)
                return JsonConvert.SerializeObject(new { Success = false, Message = $"Local account not found. You wallet is not the owner of this NFT." });

            bool sigGood = false;
            var completedOwnershipScript = "";

            while (!sigGood)
            {
                var randomKey = RandomStringUtility.GetRandomStringOnlyLetters(8, false);
                var timestamp = TimeUtil.GetTime();

                var sigMessage = $"{randomKey}.{timestamp}";

                var sigScript = SignatureService.CreateSignature(sigMessage, localAccount.GetPrivKey, localAccount.PublicKey);

                completedOwnershipScript = $"{localAccount.Address}<>{sigMessage}<>{sigScript}<>{scUID}";

                var sigVerifies = SignatureService.VerifySignature(localAccount.Address, sigMessage, sigScript);

                if (sigVerifies)
                    sigGood = true;
            }

            return JsonConvert.SerializeObject(new { Success = true, Message = $"Ownership Script Created.", OwnershipScript = completedOwnershipScript });
        }

        /// <summary>
        /// Adds NFT to local from network if you own it.
        /// </summary>
        /// <param name="scUID"></param>
        /// <returns></returns>
        [HttpGet("AddNFTDataFromNetwork/{scUID}")]
        public async Task<string> AddNFTDataFromNetwork(string scUID)
        {
            var scState = SmartContractStateTrei.GetSmartContractState(scUID);
            if (scState == null)
                return JsonConvert.SerializeObject(new { Success = false, Message = $"Could not located state information for Smart Contract: {scUID}" });

            if (scState.OwnerAddress.StartsWith("xRBX"))
            {
                var localReserve = ReserveAccount.GetReserveAccountSingle(scState.OwnerAddress);
                if (localReserve == null)
                    return JsonConvert.SerializeObject(new { Success = false, Message = $"Local account not found. You wallet is not the owner of this NFT." });
            }
            else
            {
                var localAccount = AccountData.GetSingleAccount(scState.OwnerAddress);

                if (localAccount == null)
                    return JsonConvert.SerializeObject(new { Success = false, Message = $"Local account not found. You wallet is not the owner of this NFT." });
            }

            var sc = SmartContractMain.SmartContractData.GetSmartContract(scUID);
            if (sc == null)
            {
                // On a task of its own: the read runs before the save's first wait, and the wait below must start at once.
                var chainUid = scState.SmartContractUID; // the chain's spelling, not the caller's
                var reads = new TaskCompletionSource();
                var create = Task.Run(async () =>
                {
                    using var place = VerifiedXCore.Trillium.ContractRequestReads.Place(); // until the read ends, which can be after the answer below
                    reads.SetResult();
                    return await SmartContractMain.SmartContractData.CreateReadCopyAsync(scState.ContractData, chainUid);
                });
                await Task.WhenAny(reads.Task, create); // the time to answer in begins with the read: waiting for a place is not reading
                if (await Task.WhenAny(create, Task.Delay(TimeSpan.FromSeconds(Globals.NFTTimeout))) != create)
                {
                    SCLogUtility.Log("Failed to decompile smart contract for transfer in time.", "SCV1Controller.AddNFTDataFromNetwork()");
                    return JsonConvert.SerializeObject(new { Success = false, Message = $"NFT was not created. Failed to decompile smart contract." });
                }

                // The answer says what was saved: a body that does not read, or whose copy would be past its size, leaves none.
                if (!await create)
                    return JsonConvert.SerializeObject(new { Success = false, Message = $"NFT was not created. Its contract could not be read." });
                if (SmartContractMain.SmartContractData.GetSmartContract(chainUid)?.TextsOnChain == true)
                    return JsonConvert.SerializeObject(new { Success = true, Message = $"NFT Created. Its texts are longer than a wallet copy keeps: they are read from the chain." });

                return JsonConvert.SerializeObject(new { Success = true, Message = $"NFT Created." });
            }
            else
            {
                SCLogUtility.Log("SC was not null. Contract already exist.", "SCV1Controller.AddNFTDataFromNetwork()");
                return JsonConvert.SerializeObject(new { Success = false, Message = $"NFT Already Exist." });
            }
        }

        /// <summary>
        /// Creates ownership script RSRV compatible
        /// </summary>
        /// <param name="request"></param>
        /// <returns></returns>
        [HttpPost("ProveOwnership")]
        public async Task<string> ProveOwnership([FromBody] ProveOwnershipRequest request)
        {
            var (scUID, password) = (request.SmartContractUID, request.Password);
            var output = "";

            var scState = SmartContractStateTrei.GetSmartContractState(scUID);
            if (scState == null)
                return JsonConvert.SerializeObject(new { Success = false, Message = $"Could not located state information for Smart Contract: {scUID}" });

            if(scState.OwnerAddress.StartsWith("xRBX"))
            {
                var localReserve = ReserveAccount.GetReserveAccountSingle(scState.OwnerAddress);
                if(localReserve == null)
                    return JsonConvert.SerializeObject(new { Success = false, Message = $"Local account not found. You wallet is not the owner of this NFT." });

                if(string.IsNullOrEmpty(password))
                    return JsonConvert.SerializeObject(new { Success = false, Message = $"Password cannot be empty for Reserve Account." });

                bool sigGood = false;
                var completedOwnershipScript = "";
                var privateKey = ReserveAccount.GetPrivateKey(localReserve, password, true);
                if (privateKey == null) // no signature verifies without it, and the loop below goes on until one does
                    return JsonConvert.SerializeObject(new { Success = false, Message = $"Password is not correct for the Reserve Account {localReserve.Address}." });

                while (!sigGood)
                {
                    var randomKey = RandomStringUtility.GetRandomStringOnlyLetters(8, false);
                    var timestamp = TimeUtil.GetTime();

                    var sigMessage = $"{randomKey}.{timestamp}";

                    var sigScript = SignatureService.CreateSignature(sigMessage, privateKey, localReserve.PublicKey);

                    completedOwnershipScript = $"{localReserve.Address}<>{sigMessage}<>{sigScript}<>{scUID}";

                    var sigVerifies = SignatureService.VerifySignature(localReserve.Address, sigMessage, sigScript);

                    if (sigVerifies)
                        sigGood = true;
                }

                return JsonConvert.SerializeObject(new { Success = true, Message = $"Ownership Script Created.", OwnershipScript = completedOwnershipScript });
            }
            else
            {
                var localAccount = AccountData.GetSingleAccount(scState.OwnerAddress);

                if (localAccount == null)
                    return JsonConvert.SerializeObject(new { Success = false, Message = $"Local account not found. You wallet is not the owner of this NFT." });

                bool sigGood = false;
                var completedOwnershipScript = "";

                while (!sigGood)
                {
                    var randomKey = RandomStringUtility.GetRandomStringOnlyLetters(8, false);
                    var timestamp = TimeUtil.GetTime();

                    var sigMessage = $"{randomKey}.{timestamp}";

                    var sigScript = SignatureService.CreateSignature(sigMessage, localAccount.GetPrivKey, localAccount.PublicKey);

                    completedOwnershipScript = $"{localAccount.Address}<>{sigMessage}<>{sigScript}<>{scUID}";

                    var sigVerifies = SignatureService.VerifySignature(localAccount.Address, sigMessage, sigScript);

                    if (sigVerifies)
                        sigGood = true;
                }

                return JsonConvert.SerializeObject(new { Success = true, Message = $"Ownership Script Created.", OwnershipScript = completedOwnershipScript });
            }

            
        }

        /// <summary>
        /// Verify Ownership Script
        /// </summary>
        /// <param name="ownershipScript"></param>
        /// <returns></returns>
        [HttpGet("VerifyOwnership/{**ownershipScript}")]
        public async Task<string> VerifyOwnership(string ownershipScript)
        {
            try
            {
                var osArray = ownershipScript.Split(new string[] { "<>" }, StringSplitOptions.None);

                if (osArray == null)
                    return JsonConvert.SerializeObject(new { Success = false, Message = $"Owner script was not formatted properly." });

                bool timeExpired = false;
                var address = osArray[0];
                var message = osArray[1].Replace("%2F", "/");
                var sigScript = osArray[2].Replace("%2F", "/");
                var scUID = osArray[3].Replace("%2F", "/");

                var messageArray = message.Split(".");

                var timeParse = int.TryParse(messageArray[1], out int timeCreated);

                if(!timeParse)
                    return JsonConvert.SerializeObject(new { Success = false, Message = $"Could not parse time." });

                var currentTime = TimeUtil.GetTime();

                if(currentTime > timeCreated + 3600)
                    timeExpired = true;

                if (address == null || message == null || sigScript == null)
                    return JsonConvert.SerializeObject(new { Success = false, Message = $"Owner script was not formatted properly.", IsTimeExpired = true });

                var isSigGood = SignatureService.VerifySignature(address, message, sigScript);

                if (isSigGood == false)
                    return JsonConvert.SerializeObject(new { Success = false, Message = $"Ownership --> NOT VERIFIED <--", IsTimeExpired = true });

                var scState = SmartContractStateTrei.GetSmartContractState(scUID);

                if(scState == null)
                    return JsonConvert.SerializeObject(new { Success = false, Message = $"SC State was not found.", IsTimeExpired = true });

                if(scState.OwnerAddress != address)
                    return JsonConvert.SerializeObject(new { Success = false, Message = $"State owner does not match supplied address." });

                return JsonConvert.SerializeObject(new { Success = true, Message = $"Ownership  --> VERIFIED <--", IsTimeExpired = timeExpired });
            }
            catch
            {
                return JsonConvert.SerializeObject(new { Success = false, Message = $"Ownership  --> NOT VERIFIED <--", IsTimeExpired = true });
            }
            
        }

        /// <summary>
        /// DO NOT USE - Creates a transaction that burns the desired NFT
        /// </summary>
        /// <param name="scUID"></param>
        /// <returns></returns>
        [HttpGet("BurnBypass/{scUID}")]
        public async Task<string> BurnBypass(string scUID)
        {
            var output = "";

            string? notSent = null;
            var tx = await SmartContractService.BurnSmartContractBypass(scUID, onNotSent: why => notSent = why);

            var txJson = JsonConvert.SerializeObject(tx);
            output = notSent ?? txJson;
               

            return output;
        }

        /// <summary>
        /// Creates a transaction to evolve an NFT
        /// </summary>
        /// <param name="id"></param>
        /// <param name="toAddress"></param>
        /// <returns></returns>
        [HttpGet("Evolve/{id}/{toAddress}")]
        public async Task<string> Evolve(string id, string toAddress)
        {
            var output = "";

            toAddress = toAddress.ToAddressNormalize();

            string? notSent = null;
            var tx = await SmartContractService.EvolveSmartContract(id, toAddress, onNotSent: why => notSent = why);

            if (notSent != null)
            {
                output = notSent;
            }
            else if (tx == null)
            {
                output = "Failed to Evolve - TX";
            }
            else
            {
                var txJson = JsonConvert.SerializeObject(tx);
                output = txJson;
            }

            return output;
        }

        /// <summary>
        /// Creates a transaction to devolve an NFT
        /// </summary>
        /// <param name="id"></param>
        /// <param name="toAddress"></param>
        /// <returns></returns>
        [HttpGet("Devolve/{id}/{toAddress}")]
        public async Task<string> Devolve(string id, string toAddress)
        {
            string output;

            toAddress = toAddress.ToAddressNormalize();

            string? notSent = null;
            var tx = await SmartContractService.DevolveSmartContract(id, toAddress, onNotSent: why => notSent = why);

            if (notSent != null)
            {
                output = notSent;
            }
            else if (tx == null)
            {
                output = "Failed to Devolve - TX";
            }
            else
            {
                var txJson = JsonConvert.SerializeObject(tx);
                output = txJson;
            }

            return output;
        }

        /// <summary>
        /// Creates a transaction to evolve an NFT to a specfic state
        /// </summary>
        /// <param name="id"></param>
        /// <param name="toAddress"></param>
        /// <param name="evolveState"></param>
        /// <returns></returns>
        [HttpGet("EvolveSpecific/{id}/{toAddress}/{evolveState}")]
        public async Task<string> EvolveSpecific(string id, string toAddress, int evolveState)
        {
            string output;

            toAddress = toAddress.ToAddressNormalize();

            string? notSent = null;
            var tx = await SmartContractService.ChangeEvolveStateSpecific(id, toAddress, evolveState, onNotSent: why => notSent = why);

            if (notSent != null)
            {
                output = notSent;
            }
            else if (tx == null)
            {
                output = "Failed to Change State - TX";
            }
            else
            {
                var txJson = JsonConvert.SerializeObject(tx);
                output = txJson;
            }

            return output;
        }

        /// <summary>
        ///  Makes NFT public for DST shop
        /// </summary>
        /// <param name="id"></param>
        /// <returns></returns>
        [HttpGet("ChangeNFTPublicState/{id}")]
        public async Task<string> ChangeNFTPublicState(string id)
        {
            var output = "";

            //Get SmartContractMain.IsPublic and set to True.
            var sc = SmartContractMain.SmartContractData.GetSmartContract(id);
            if(sc != null)
            {
                sc.IsPublic ^= true;
                SmartContractMain.SmartContractData.UpdateSmartContract(sc);
            }
            return output;
        }
        /// <summary>
        ///  Attempt to call media from beacon
        /// </summary>
        /// <param name="scUID"></param>
        /// <returns></returns>
        [HttpGet("CallMediaFromBeacon/{scUID}")]
        public async Task<string> CallMediaFromBeacon(string scUID)
        {
            var output = "";

            //Get SmartContractMain.IsPublic and set to True.
            var scState = SmartContractStateTrei.GetSmartContractState(scUID);

            if(scState == null)
                return JsonConvert.SerializeObject(new { Success = false, Message = "scState record was null. Please ensure blocks are synced to height." });

            var locators = scState.Locators;
            var md5List = scState.MD5List;

            var account = AccountData.GetSingleAccount(scState.OwnerAddress);

            if(account == null)
                return JsonConvert.SerializeObject(new { Success = false, Message = "You are not the registered owner of this NFT." });

            var sc = SmartContractMain.SmartContractData.GetSmartContract(scUID);

            if (sc == null)
                return JsonConvert.SerializeObject(new { Success = false, Message = "Smart contract was not found locally." });

            if(locators == null || md5List== null)
                return JsonConvert.SerializeObject(new { Success = false, Message = "Locators and/or MD5 List cannot be null." });

            var assetList = await MD5Utility.GetAssetList(md5List);
            var aqResult = AssetQueue.CreateAssetQueueItem(scUID, account.Address, locators, md5List, assetList, AssetQueue.TransferType.Download, true);
            SCLogUtility.Log($"NFT Transfer - Asset Queue items created.", "SCV1Controller.CallMediaFromBeacon()");

            output = JsonConvert.SerializeObject(new { Success = true, Message = "Call to beacon process has started. Please check your NFT or logs for more details." });
            
            return output;
        }

        /// <summary>
        ///  Creates thumbnails for known image types
        /// </summary>
        /// <param name="scUID"></param>
        /// <returns></returns>
        [HttpGet("CreateThumbnails/{scUID}")]
        public async Task<string> CreateThumbnails(string scUID)
        {
            var output = "";

            //Get SmartContractMain.IsPublic and set to True.
            var sc = SmartContractMain.SmartContractData.GetSmartContract(scUID);
            if (sc != null)
            {
                _ = NFTAssetFileUtility.GenerateThumbnails(scUID);
                output = JsonConvert.SerializeObject(new { Success = true, Message = "Thumbnail generation process started." });
            }
            return output;
        }

        /// <summary>
        /// Returns the NFTs asset location.
        /// </summary>
        /// <param name="scUID"></param>
        /// <param name="fileName"></param>
        /// <returns></returns>
        [HttpGet("GetNFTAssetLocation/{scUID}/{**fileName}")]
        public async Task<string> GetNFTAssetLocation(string scUID, string fileName)
        {
            var output = "";

            try
            {
                output = NFTAssetFileUtility.NFTAssetPath(fileName, scUID);
            }
            catch { output = "Error"; }

            return output;

        }

        /// <summary>
        /// returns the smart contract data generated from on chain information
        /// </summary>
        /// <param name="id"></param>
        /// <returns></returns>
        [HttpGet("GetSmartContractData/{id}")]
        public async Task<string> GetSmartContractData(string id)
        {
            var output = "";
            bool exit = false;
            while (!exit)
            {
                if(!Globals.TreisUpdating)
                {
                    var scStateTrei = SmartContractStateTrei.GetSmartContractState(id);
                    if (scStateTrei != null)
                    {
                        var scMain = SmartContractMain.ReadStored(scStateTrei);
                        scMain.SmartContractUID = scStateTrei.SmartContractUID; // the chain's id, which the code need not give
                        TokenIconFormat.BlankUndrawableIcons(scMain);
                        output = JsonConvert.SerializeObject(new { SmartContractMain = scMain, CurrentOwner = scStateTrei.OwnerAddress });
                    }
                    exit = true;
                }
                else
                {
                    await Task.Delay(50);
                }
                
            }

            return output;
        }

        /// <summary>
        /// Test dynamic NFT 
        /// </summary>
        /// <param name="id"></param>
        /// <returns></returns>
        [HttpGet("TestDynamicNFT/{id}")]
        public async Task<string> TestDynamicNFT(string id)
        {
            var output = "";

            var sc = SmartContractMain.SmartContractData.GetSmartContract(id);

            var result = await SmartContractReaderService.ReadSmartContract(sc);

            var scMain = result.Item2;
            var scCode = result.Item1;

            var bytes = Encoding.Unicode.GetBytes(scCode);
            var scBase64 = bytes.ToCompress().ToBase64();

            SmartContractMain.SmartContractData.CreateSmartContract(scBase64);

            return output;
        }

        /// <summary>
        /// Test if smart contract is present.
        /// </summary>
        /// <param name="id"></param>
        /// <param name="toAddress"></param>
        /// <returns></returns>
        [HttpGet("TestRemove/{id}/{toAddress}")]
        public async Task<string> TestRemove(string id, string toAddress)
        {
            var output = "";

            toAddress = toAddress.ToAddressNormalize();

            var sc = SmartContractMain.SmartContractData.GetSmartContract(id);
            if (sc != null)
            {
                if (sc.IsPublished == true)
                {
                    var result = await SmartContractReaderService.ReadSmartContract(sc);

                    var scText = result.Item1;
                    var bytes = Encoding.Unicode.GetBytes(scText);
                    var compressBase64 = SmartContractUtility.Compress(bytes).ToBase64();

                    SmartContractMain.SmartContractData.CreateSmartContract(compressBase64);

                }
                else
                {
                    output = "Smart Contract Found, but has not been minted.";
                }
            }
            else
            {
                output = "No Smart Contract Found Locally.";
            }

            return output;
        }
    }
}
