using System.Buffers;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Http.Connections.Features;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.WebUtilities;

namespace VerifiedXCore.P2P
{
    /// <summary>
    /// The node's hubs, on the P2P port and the validator port, are reached over WebSockets only, and the node's own hub
    /// connections ask for nothing else. A WebSocket connection is one TCP connection, which each port's connection guard
    /// counts (<see cref="P2PConnectionLimits.Server"/>, <see cref="P2PConnectionLimits.ValidatorPort"/>). Long polling and server-sent events carry each hub connection over
    /// short HTTP requests instead, so one TCP connection could open many hub connections and fill each one's receive
    /// buffer, none of which the limits saw. The server makes a hub connection only when its socket opens: a negotiate is
    /// answered here and leaves nothing behind, so what the port holds is what its limits count.
    /// </summary>
    public static class HubTransports
    {
        /// <summary>The one transport the node's hubs take and its hub connections ask for.</summary>
        public const HttpTransportType Allowed = HttpTransportType.WebSockets;

        /// <summary>A hub's options: it offers and takes WebSockets only.</summary>
        public static void WebSocketsOnly(HttpConnectionDispatcherOptions options) => options.Transports = Allowed;

        /// <summary>
        /// On a hub's connection path (not its negotiate path) only the request that opens a WebSocket is taken; any
        /// other ends here with 405, its body unread. The socket opens a hub connection of its own, whatever connection
        /// its request names: none is waiting for it (<see cref="AnswerNegotiateAsync"/>). Placed after routing, so the
        /// request's endpoint is known.
        /// </summary>
        public static IApplicationBuilder UseWebSocketOnlyHubs(this IApplicationBuilder app) => app.Use(async (context, next) =>
        {
            var place = PlaceOf(context)?.Place;
            var isFirst = place is { Asked: false };
            if (place != null) place.Asked = true;
            var endpoint = context.GetEndpoint();
            if (endpoint?.Metadata.GetMetadata<HubMetadata>() == null)
            {
                await next(context);
                return;
            }
            if (endpoint.Metadata.GetMetadata<NegotiateMetadata>() != null)
            {
                await AnswerNegotiateAsync(context, isFirst);
                return;
            }
            if (!OpensAWebSocket(context))
            {
                context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
                return;
            }
            // With no id the hub makes the connection now, for this socket.
            context.Request.Query = new QueryCollection(context.Request.Query
                .Where(q => !string.Equals(q.Key, "id", StringComparison.OrdinalIgnoreCase)).ToDictionary(q => q.Key, q => q.Value));
            context.Response.OnStarting(() =>
            {
                if (context.Response.StatusCode == StatusCodes.Status101SwitchingProtocols && PlaceOf(context) is { } held)
                    held.Limits.HubOpenedOn(held.Place);
                return Task.CompletedTask;
            });
            await next(context);
        });

        /// <summary>
        /// Answers a hub's negotiate as the server would, with WebSockets alone on offer, and holds nothing for it: the
        /// server's own answer keeps a hub connection waiting for its socket. A client still gets an id, which it needs to
        /// go on and which opens nothing. The connection the request came over closes with the answer, and its place goes
        /// to the client's socket if the port has no other (<see cref="P2PConnectionLimits.TryAdmit"/>).
        /// </summary>
        private static async Task AnswerNegotiateAsync(HttpContext context, bool isFirst)
        {
            context.Response.Headers.Connection = "close";
            if (!HttpMethods.IsPost(context.Request.Method))
            {
                context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
                return;
            }

            var version = 0; // a client that names none speaks the first
            var understood = !context.Request.Query.TryGetValue("negotiateVersion", out var asked)
                             || (int.TryParse(asked.ToString(), out version) && version >= 0);
            var id = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(16));
            var answer = new ArrayBufferWriter<byte>(256);
            NegotiateProtocol.WriteResponse(understood
                ? new NegotiationResponse
                {
                    Version = Math.Min(version, 1),
                    ConnectionId = id,
                    ConnectionToken = id,
                    AvailableTransports = new List<AvailableTransport>
                    {
                        new()
                        {
                            Transport = nameof(HttpTransportType.WebSockets),
                            TransferFormats = new List<string> { nameof(TransferFormat.Text), nameof(TransferFormat.Binary) },
                        },
                    },
                }
                : new NegotiationResponse { Error = "The client requested an invalid protocol version." }, answer);

            context.Response.ContentType = "application/json";
            context.Response.ContentLength = answer.WrittenCount;
            // Before the answer goes out: the client's socket may arrive the moment it has it.
            if (understood && EndsWithItsAnswer(context, isFirst) && PlaceOf(context) is { } held) held.Limits.NegotiatedOn(held.Place);
            await context.Response.Body.WriteAsync(answer.WrittenMemory, context.RequestAborted);
        }

        /// <summary>
        /// Whether the connection ends as soon as this request is answered, whatever its sender does. One whose request has a
        /// body does not, as the server waits for the rest of it, nor may one with earlier answers that its sender has not
        /// read. A hub client's own negotiate has neither. Any other keeps its place until it has closed, so that nobody
        /// fills the room for closing connections (<see cref="P2PConnectionLimits.Closing"/>) with them.
        /// </summary>
        private static bool EndsWithItsAnswer(HttpContext context, bool isFirst) =>
            isFirst && context.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody == false;

        /// <summary>
        /// Whether a hub connection's place went to a newcomer (<see cref="P2PConnectionLimits.TryAdmit"/>). It is closed, but
        /// the hub still goes through the calls that had arrived; none of them is run any more, so that it ends at once.
        /// </summary>
        internal static bool GaveItsPlaceUp(HubCallerContext caller) =>
            caller.ConnectionAborted.IsCancellationRequested
            && caller.Features?.Get<IHttpContextFeature>()?.HttpContext is { } context && PlaceOf(context) is { Place.GivenUp: true };

        /// <summary>The place the request's connection holds, with the limits that admitted it; null on a port without them.</summary>
        private static (P2PConnectionLimits Limits, P2PConnectionLimits.Held Place)? PlaceOf(HttpContext context)
        {
            var items = context.Features.Get<IConnectionItemsFeature>()?.Items;
            return items != null
                && items.TryGetValue(typeof(P2PConnectionLimits), out var guard) && guard is P2PConnectionLimits limits
                && items.TryGetValue(typeof(P2PConnectionLimits.Held), out var held) && held is P2PConnectionLimits.Held place
                ? (limits, place) : null;
        }

        /// <summary>A GET that asks to be upgraded to a WebSocket (RFC 6455, section 4.1).</summary>
        private static bool OpensAWebSocket(HttpContext context) =>
            HttpMethods.IsGet(context.Request.Method)
            && context.Features.Get<IHttpUpgradeFeature>()?.IsUpgradableRequest == true
            && context.Request.Headers.Upgrade.ToString().Contains("websocket", StringComparison.OrdinalIgnoreCase);
    }
}
