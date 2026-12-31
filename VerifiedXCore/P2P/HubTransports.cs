using System.Collections.Concurrent;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;

namespace VerifiedXCore.P2P
{
    /// <summary>
    /// The node's hubs, on the P2P port and the validator port, are reached over WebSockets only, and the node's own hub
    /// connections ask for nothing else. A WebSocket connection is one TCP connection, which each port's connection guard
    /// counts (<see cref="P2PConnectionLimits.Server"/>, <see cref="P2PConnectionLimits.ValidatorPort"/>). Long polling and server-sent events carry each hub connection over
    /// short HTTP requests instead, so one TCP connection could open many hub connections and fill each one's receive
    /// buffer, none of which the limits saw. A hub connection negotiated but not yet opened is held by the server too: it
    /// takes a place of the same limits until its socket opens or the server forgets it.
    /// </summary>
    public static class HubTransports
    {
        /// <summary>The one transport the node's hubs take and its hub connections ask for.</summary>
        public const HttpTransportType Allowed = HttpTransportType.WebSockets;

        /// <summary>A hub's options: it offers and takes WebSockets only.</summary>
        public static void WebSocketsOnly(HttpConnectionDispatcherOptions options) => options.Transports = Allowed;

        /// <summary>
        /// Hub connections negotiated and not yet opened, by the token their socket names (<c>id</c>), with the place
        /// each holds.
        /// </summary>
        private static readonly ConcurrentDictionary<string, (P2PConnectionLimits Limits, P2PConnectionLimits.Held Place)> _negotiated = new(StringComparer.Ordinal);

        /// <summary>Hub connections negotiated and not yet opened that hold a place of <paramref name="limits"/>.</summary>
        internal static int NegotiatedCount(P2PConnectionLimits limits) => _negotiated.Values.Count(v => v.Limits == limits);

        /// <summary>
        /// On a hub's connection path (not its negotiate path) only the request that opens a WebSocket is taken; any
        /// other ends here with 405. The hub's own transport check refuses a long-polling or event-stream GET, but a POST
        /// to a negotiated connection that has no transport yet is written into that connection's buffer whatever the
        /// hub allows. A negotiate takes a place of the limits that admitted its TCP connection, before the server makes
        /// the hub connection; with no place left the request is cut off, as the guard cuts off a connection it has no room for.
        /// The place is given back when the connection's socket opens (101), or once the server has forgotten a
        /// connection that was never opened (its DisconnectTimeout, which the server checks each second, and a second
        /// more). Placed after routing, so the request's endpoint is known.
        /// </summary>
        public static IApplicationBuilder UseWebSocketOnlyHubs(this IApplicationBuilder app)
        {
            var forgottenAfter = (app.ApplicationServices.GetService<IOptions<ConnectionOptions>>()?.Value.DisconnectTimeout
                                  ?? TimeSpan.FromSeconds(15)) + TimeSpan.FromSeconds(2);
            return app.Use(async (context, next) =>
            {
                var endpoint = context.GetEndpoint();
                if (endpoint?.Metadata.GetMetadata<HubMetadata>() == null)
                {
                    await next(context);
                    return;
                }
                if (endpoint.Metadata.GetMetadata<NegotiateMetadata>() != null)
                {
                    await NegotiateAsync(context, next, forgottenAfter);
                    return;
                }
                if (!OpensAWebSocket(context))
                {
                    context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
                    return;
                }
                var token = context.Request.Query["id"].ToString();
                context.Response.OnStarting(() =>
                {
                    if (context.Response.StatusCode == StatusCodes.Status101SwitchingProtocols)
                    {
                        if (token.Length > 0) GiveBack(token);
                        MarkHubOpened(context);
                    }
                    return Task.CompletedTask;
                });
                await next(context);
            });
        }

        private static async Task NegotiateAsync(HttpContext context, RequestDelegate next, TimeSpan forgottenAfter)
        {
            var limits = context.Features.Get<IConnectionItemsFeature>()?.Items.TryGetValue(typeof(P2PConnectionLimits), out var guard) == true
                ? guard as P2PConnectionLimits
                : null;
            if (limits == null)
            {
                await next(context);
                return;
            }
            var place = limits.TryAdmit(context.Connection.RemoteIpAddress);
            if (place == null)
            {
                context.Abort();
                return;
            }

            string? token = null;
            var body = context.Response.Body;
            using var answer = new MemoryStream();
            try
            {
                context.Response.Body = answer;
                await next(context);
                token = NegotiatedToken(context.Response.StatusCode, answer);
            }
            finally
            {
                context.Response.Body = body;
                if (token != null && _negotiated.TryAdd(token, (limits, place)))
                    _ = Task.Delay(forgottenAfter).ContinueWith(_ => GiveBack(token), TaskScheduler.Default);
                else
                    limits.Release(place);
            }
            answer.Position = 0;
            await answer.CopyToAsync(body, context.RequestAborted);
        }

        /// <summary>The token a negotiate answer hands out (connectionToken, or connectionId before version 1), or null.</summary>
        private static string? NegotiatedToken(int status, MemoryStream answer)
        {
            if (status != StatusCodes.Status200OK || answer.Length == 0) return null;
            try
            {
                using var json = System.Text.Json.JsonDocument.Parse(answer.ToArray());
                foreach (var name in new[] { "connectionToken", "connectionId" })
                    if (json.RootElement.TryGetProperty(name, out var value) && value.ValueKind == System.Text.Json.JsonValueKind.String
                        && !string.IsNullOrEmpty(value.GetString()))
                        return value.GetString();
                return null;
            }
            catch (System.Text.Json.JsonException)
            {
                return null;
            }
        }

        /// <summary>The connection's place in the limits that admitted it is one a hub connection has opened on.</summary>
        private static void MarkHubOpened(HttpContext context)
        {
            var items = context.Features.Get<IConnectionItemsFeature>()?.Items;
            if (items == null) return;
            if (items.TryGetValue(typeof(P2PConnectionLimits), out var guard) && guard is P2PConnectionLimits limits
                && items.TryGetValue(typeof(P2PConnectionLimits.Held), out var held) && held is P2PConnectionLimits.Held place)
                limits.HubOpenedOn(place);
        }

        private static void GiveBack(string token)
        {
            if (_negotiated.TryRemove(token, out var held))
                held.Limits.Release(held.Place);
        }

        /// <summary>A GET that asks to be upgraded to a WebSocket (RFC 6455, section 4.1).</summary>
        private static bool OpensAWebSocket(HttpContext context) =>
            HttpMethods.IsGet(context.Request.Method)
            && context.Features.Get<IHttpUpgradeFeature>()?.IsUpgradableRequest == true
            && context.Request.Headers.Upgrade.ToString().Contains("websocket", StringComparison.OrdinalIgnoreCase);
    }
}
