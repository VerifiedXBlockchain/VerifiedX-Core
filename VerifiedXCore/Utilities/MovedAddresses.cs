using Microsoft.AspNetCore.Mvc.Infrastructure;
using Newtonsoft.Json;
using VerifiedXCore.Controllers;

namespace VerifiedXCore.Utilities
{
    /// <summary>
    /// The wallet API's addresses that used to carry a password, private key, recovery phrase or restore code. An address ends up
    /// in proxy logs, browser history and monitoring, so each of them takes it in the body of a POST now and the API password in
    /// a header. A request in the old form is not carried out: it is told the new one. Nothing of the request is in the answer.
    /// </summary>
    public static class MovedAddresses
    {
        /// <summary>A route's address, and every field of the body it takes now.</summary>
        internal static readonly IReadOnlyDictionary<string, string> Bodies = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["api/V1/UnlockWallet"] = "Password",
            ["api/V1/LockWallet"] = "Password",
            ["api/V1/GetEncryptedPassword"] = "Password",
            ["api/V1/GetEncryptWallet"] = "Password",
            ["api/V1/GetDecryptWallet"] = "Password",
            ["api/V1/GetRestoreHDWallet"] = "Mnemonic. Optional: ExactSpacing",
            ["api/V1/ImportPrivateKey"] = "PrivateKey. Optional: Scan, Legacy",
            ["api/V1/CreateSignatureFromPrivateKey"] = "PrivateKey, Message. Optional: Legacy",
            ["btcapi/BTCV2/ImportPrivateKey"] = "PrivateKey. Optional: AddressFormat",
            ["rsapi/RSV1/GetReserveAccountNFTAssets"] = "SmartContractUID, Address, Password",
            ["rsapi/RSV1/DecodeRestoreCode"] = "RestoreCode",
            ["rsapi/RSV1/PublishReserveAccount"] = "Address, Password",
            ["rsapi/RSV1/CallBackReserveAccountTx"] = "Hash, Password",
            ["rsapi/RSV1/RecoverReserveAccountTx"] = "RestoreCode, Address, Password. Optional: Take, Leave",
            ["rsapi/RSV1/UnlockReserveAccount"] = "Address, Password. Optional: UnlockTime",
            ["scapi/SCV1/ProveOwnership"] = "SmartContractUID. Optional: Password (when a reserve account owns the contract)",
        };

        /// <summary>The one route above that still answers a GET: for a contract that no reserve account owns, whose id alone is in the address.</summary>
        private const string AlsoAsked = "scapi/SCV1/ProveOwnership";

        private static HashSet<string>? _actions;

        /// <summary>Goes after UseRouting.</summary>
        public static IApplicationBuilder UseMovedAddresses(this IApplicationBuilder app) => app.Use(async (context, next) =>
        {
            if (Moved(context) is { } where)
            {
                context.Response.StatusCode = StatusCodes.Status410Gone;
                context.Response.ContentType = "application/json";
                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Result = "Fail", Message = where }));
                return;
            }
            await next();
        });

        private static string? Moved(HttpContext context)
        {
            var parts = (context.Request.Path.Value ?? "").Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 3) return null;

            var address = string.Join('/', parts.Take(3));
            if (Bodies.TryGetValue(address, out var body))
            {
                var also = string.Equals(address, AlsoAsked, StringComparison.OrdinalIgnoreCase);
                if (parts.Length == 3 ? HttpMethods.IsPost(context.Request.Method) : also && parts.Length == 4) return null;
                return $"A password or key is no longer taken from the address. Send POST /{Bodies.Keys.First(k => string.Equals(k, address, StringComparison.OrdinalIgnoreCase))} with a JSON body that holds: {body}.";
            }

            // {api}/{controller}/{API password}/{action}: matches nothing now.
            if (parts.Length < 4 || context.GetEndpoint() != null) return null;
            _actions ??= context.RequestServices.GetRequiredService<IActionDescriptorCollectionProvider>().ActionDescriptors.Items
                .Select(a => string.Join('/', (a.AttributeRouteInfo?.Template ?? "").Split('/').Take(3)))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            return _actions.Contains($"{parts[0]}/{parts[1]}/{parts[3]}")
                ? $"The API password is no longer taken from the address. Leave it out there and send it in the {ActionFilterController.ApiPasswordHeader} header."
                : null;
        }
    }
}
