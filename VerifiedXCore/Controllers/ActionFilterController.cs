using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Controllers
{
    public class ActionFilterController : ActionFilterAttribute
    {
        /// <summary>Actions callable without the API token. GetDebugInfo is not one: it dumps the node's settings,
        /// peers and balances, and the GUI (which sends the token) is its only intended caller.</summary>
        public static List<string> ApprovedMethodList = new List<string> { "Mother", "Egg", "CheckStatus", "GetCLIVersion", "GetWalletInfo", "NetworkMetrics", "SyncBalances" };

        /// <summary>
        /// Controllers served without this filter: the explorer, a read-only public surface whose own page and clients
        /// call it without the API token. Every other controller on the wallet host must carry the filter (a test checks).
        /// </summary>
        public static readonly HashSet<string> FilterExemptControllers = new(StringComparer.Ordinal) { "Explorer" };

        public const string LockedWalletMessage = "You must type in your encryption password first!";

        public override void OnActionExecuting(ActionExecutingContext filterContext)
        {
            NotRelayedAnswer.Start(filterContext.HttpContext);

            // Resolve the real controller/action from the descriptor. The old code matched any route
            // VALUE (e.g. a path segment equal to "SendTransaction") and read the action positionally.
            var descriptor = filterContext.ActionDescriptor as ControllerActionDescriptor;
            var controllerName = descriptor?.ControllerName ?? filterContext.RouteData.Values["controller"]?.ToString();
            var actionName = descriptor?.ActionName ?? filterContext.RouteData.Values["action"]?.ToString();

            // Security checks FAIL CLOSED: an exception here used to be swallowed and the request then
            // proceeded as if every check had passed.
            try
            {
                if (Globals.AlwaysRequireAPIPassword == true)
                {
                    var somepass = filterContext.RouteData.Values.ContainsKey("somePassword");
                    if (somepass)
                    {
                        var pass = filterContext.RouteData.Values["somePassword"].ToString();
                        var passCheck = Globals.APIPassword.ToDecrypt(pass);
                        if (passCheck == pass && passCheck != "Fail")
                        {
                            //Allow command to process
                        }
                        else
                        {
                            filterContext.Result = new StatusCodeResult(403);
                        }
                    }
                    else
                    {
                        filterContext.Result = new StatusCodeResult(403);
                    }
                }

                if(Globals.APIToken != null)
                {
                    bool bypass = actionName != null && ApprovedMethodList.Contains(actionName);

                    var apiToken = filterContext.HttpContext.Request.Headers["apitoken"];
                    if(apiToken != Globals.APIToken.ToUnsecureString() && !bypass)
                    {
                        filterContext.Result = new StatusCodeResult(403);
                    }
                }

                // BB-3: default deny while the wallet is encrypted and locked. Only actions listed in
                // LockedWalletPolicy (reads, raw externally-signed relays, unlock/status) may run; every
                // other action — including any route added later — is refused until unlock.
                if (filterContext.Result == null && LockedWalletPolicy.WalletIsLocked() &&
                    !LockedWalletPolicy.IsAllowedWhileLocked(controllerName, actionName))
                {
                    filterContext.HttpContext.Response.StatusCode = 401;
                    filterContext.Result = new UnauthorizedObjectResult(LockedWalletMessage);
                }
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"API security filter failed for {controllerName}/{actionName}: {ex.Message}", "ActionFilterController.OnActionExecuting()");
                filterContext.Result = new StatusCodeResult(500);
                return;
            }

            try
            {
                var actionArguments = filterContext.ActionArguments.Count();

                string actionKeysStr = "";
                if(actionArguments > 0)
                {
                    filterContext.ActionArguments.Keys.ToList().ForEach(x => {
                        actionKeysStr += x + ", ";
                    });
                }

                // VX-12: routes that touch key material (GetAllAddresses, GetAllReserveAccounts,
                // GetBitcoinAccountList) are no longer excluded from the API log.
                List<string> APIExclusionList = new List<string> { "SendBlock", "GetWalletInfo", "GetValidatorAddresses",
                    "GetAllLocalTX", "GetSuccessfulLocalTX", "GetFailedLocalTX", "GetPendingLocalTX", "GetMinedLocalTX", "GetAllTopics",
                    "GetActiveTopics", "GetInactiveTopics", "GetMyTopics", "GetAllSmartContracts", "GetMintedSmartContracts", "CheckStatus",
                    "GetIsWalletEncrypted", "GetMyVotes", "GetSingleSmartContract", "GetNFTAssetLocation", "GetCLIVersion", "CheckPasswordNeeded",
                    "GetBeacons", "GetValidatorInfo", "IsValidating", "NetworkMetrics", "Network", "Height", "LastBlock", "GetDecShop", "GetSummaryChatMessages",
                    "GetAllCollections", "GetSimpleShopChatMessages", "GetDecShopData", "GetShopSpecificAuction", "GetListing", "GetCollectionListings",
                    "GetSmartContractData", "GetBalances", "GetDefaultAddressType", "GetLastAccounySync", "GetTokenizedBTCList", "GetAddressTXList",
                    "GetDefaultAddressType", "GetAddressUTXOList", "GetCurrentSCOwner", "GetBitcoinTXList", "GetElectrumXState" };

                if (actionName == null || !APIExclusionList.Contains(actionName))
                {
                    if (Globals.GUI || Globals.LogAPI)
                        APILogUtility.Log($"API Called: {DateTime.Now.ToString()}. Total Number of Action Arguments: {actionArguments}. Action Keys (Only if Arguments > 0): {actionKeysStr}", $"/{controllerName}/{actionName}");
                }
            }
            catch { /* logging only */ }
        }

        /// <summary>An answer about a transaction this action sent that no peer took says so in fields (NotRelayedAnswer).</summary>
        public override void OnActionExecuted(ActionExecutedContext filterContext)
        {
            try { NotRelayedAnswer.Mark(filterContext); }
            catch (Exception ex) { ErrorLogUtility.LogError($"Marking an answer about a transaction no peer took failed: {ex.Message}", "ActionFilterController.OnActionExecuted()"); }
        }
    }
}
