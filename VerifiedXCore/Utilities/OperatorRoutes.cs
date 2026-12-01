using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Newtonsoft.Json;

namespace VerifiedXCore.Utilities
{
    /// <summary>
    /// Marks a route as the node operator's own: clearing signing records, rebuilding a store, recovering a key, a
    /// signature given on the operator's word. The mark is what guards the route. A host that maps marked routes runs
    /// <see cref="OperatorRoutes.UseOperatorRoutes"/> after routing, and that answers 403 unless the request is the
    /// operator's (<see cref="OperatorRoutes.Refusal"/>). A route does not test its caller's address itself: each route
    /// that did tested the connection only, which a web page open on the machine passes as well.
    /// </summary>
    [AttributeUsage(AttributeTargets.Method)]
    public sealed class OperatorRouteAttribute : Attribute { }

    public static class OperatorRoutes
    {
        public const string NotThisMachine = "Operator endpoint — localhost only.";

        /// <summary>
        /// Why a request is not taken as the operator's, or null. A connection from this machine is not enough: a page
        /// open in a browser on the machine connects from it too, and so does a page whose own name resolves to it. The
        /// request must also name this machine as its Host and carry no sign of coming from another site's page
        /// (<see cref="ApiRequestGuard.GetRejection"/>, the wallet API's rule with the API never opened to the network).
        /// A command-line client on the machine sends neither Origin nor Sec-Fetch-Site and passes as before.
        /// </summary>
        public static string? Refusal(HttpContext context)
        {
            var remote = context.Connection.RemoteIpAddress;
            var mapped = remote != null && remote.IsIPv4MappedToIPv6 ? remote.MapToIPv4() : remote;
            if (mapped == null || !IPAddress.IsLoopback(mapped)) return NotThisMachine;
            return ApiRequestGuard.GetRejection(context.Request.Host.Value, context.Request.Headers["Origin"].ToString(),
                context.Request.Headers["Sec-Fetch-Site"].ToString(), openApi: false);
        }

        /// <summary>Refuses a request for a marked route that is not the operator's, before the route runs. Goes after UseRouting.</summary>
        public static IApplicationBuilder UseOperatorRoutes(this IApplicationBuilder app) => app.Use(async (context, next) =>
        {
            if (context.GetEndpoint()?.Metadata.GetMetadata<OperatorRouteAttribute>() != null && Refusal(context) is { } why)
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { Success = false, Message = why }));
                return;
            }
            await next();
        });

        /// <summary>Maps a GET route of the operator's.</summary>
        public static IEndpointConventionBuilder MapOperatorGet(this IEndpointRouteBuilder endpoints, string pattern, RequestDelegate handler) =>
            endpoints.MapGet(pattern, handler).WithMetadata(new OperatorRouteAttribute());

        /// <summary>Maps a POST route of the operator's.</summary>
        public static IEndpointConventionBuilder MapOperatorPost(this IEndpointRouteBuilder endpoints, string pattern, RequestDelegate handler) =>
            endpoints.MapPost(pattern, handler).WithMetadata(new OperatorRouteAttribute());
    }
}
