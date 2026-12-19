using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.SignalR;

namespace VerifiedXCore.P2P
{
    /// <summary>
    /// The node's hubs, on the P2P port and the validator port, are reached over WebSockets only, and the node's own hub
    /// connections ask for nothing else. A WebSocket connection is one TCP connection, which the port's connection limits
    /// count (<see cref="P2PConnectionLimits"/>). Long polling and server-sent events carry each hub connection over
    /// short HTTP requests instead, so one TCP connection could open many hub connections and fill each one's receive
    /// buffer, none of which the limits saw.
    /// </summary>
    public static class HubTransports
    {
        /// <summary>The one transport the node's hubs take and its hub connections ask for.</summary>
        public const HttpTransportType Allowed = HttpTransportType.WebSockets;

        /// <summary>A hub's options: it offers and takes WebSockets only.</summary>
        public static void WebSocketsOnly(HttpConnectionDispatcherOptions options) => options.Transports = Allowed;

        /// <summary>
        /// On a hub's connection path (not its negotiate path) only the request that opens a WebSocket is taken; any
        /// other ends here with 405. The hub's own transport check refuses a long-polling or event-stream GET, but a POST
        /// to a negotiated connection that has no transport yet is written into that connection's buffer whatever the
        /// hub allows. Placed after routing, so the request's endpoint is known.
        /// </summary>
        public static IApplicationBuilder UseWebSocketOnlyHubs(this IApplicationBuilder app) => app.Use(async (context, next) =>
        {
            var endpoint = context.GetEndpoint();
            if (endpoint?.Metadata.GetMetadata<HubMetadata>() != null
                && endpoint.Metadata.GetMetadata<NegotiateMetadata>() == null
                && !OpensAWebSocket(context))
            {
                context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
                return;
            }
            await next(context);
        });

        /// <summary>A GET that asks to be upgraded to a WebSocket (RFC 6455, section 4.1).</summary>
        private static bool OpensAWebSocket(HttpContext context) =>
            HttpMethods.IsGet(context.Request.Method)
            && context.Features.Get<IHttpUpgradeFeature>()?.IsUpgradableRequest == true
            && context.Request.Headers.Upgrade.ToString().Contains("websocket", StringComparison.OrdinalIgnoreCase);
    }
}
