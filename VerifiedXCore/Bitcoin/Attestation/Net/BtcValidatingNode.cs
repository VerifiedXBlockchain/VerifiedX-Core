using System.Net.Http.Headers;
using System.Text;
using NBitcoin;

namespace VerifiedXCore.Bitcoin.Attestation.Net
{
    /// <summary>What a validating Bitcoin node says of its main chain: its tip height, and its block hash at the height asked (null above its tip).</summary>
    public sealed record BtcMainChainAnswer(long TipHeight, string? HashAt);

    /// <summary>
    /// A Bitcoin node that validates every block it follows: a full node (pruned or not) or an explorer that runs one. Its
    /// main chain is the chain with the most work among the valid ones. A report proves only that a transaction sits in a
    /// block under enough work; a block with an invalid transaction (one paying out of coins that do not exist, or more than
    /// its inputs hold) has its work all the same, and a light client follows it while it carries the most. A validating node
    /// never does. Asked which block it holds at a height, it says whether the light client's block is one Bitcoin accepts.
    /// Never trusted to show a chain: a block it names is followed only as the light client finds it, with its headers' work.
    /// </summary>
    public interface IBtcValidatingSource
    {
        string Name { get; }
        /// <summary>Its tip and its main chain's block at <paramref name="height"/>; null when it did not answer.</summary>
        Task<BtcMainChainAnswer?> MainChainAtAsync(long height, CancellationToken ct);
    }

    /// <summary>The validating nodes a signer asks: its operator's own Bitcoin node when one is configured (and then that alone), else the public explorers.</summary>
    public static class BtcValidatingSources
    {
        public static List<IBtcValidatingSource> For(Network network)
        {
            if (!string.IsNullOrWhiteSpace(Globals.BtcNodeRpc) && BtcCoreRpcSource.TryCreate(Globals.BtcNodeRpc, out var own) && own != null)
                return new List<IBtcValidatingSource> { own };
            return BtcEsploraSource.For(network).Cast<IBtcValidatingSource>().ToList();
        }

        /// <summary>The most bytes of an answer read. A height or a hash is a few dozen; nothing past this is read.</summary>
        internal const int MaxAnswerBytes = 4096;

        /// <summary>The body as text, or null when it is longer than <see cref="MaxAnswerBytes"/>.</summary>
        internal static async Task<string?> ReadSmallAsync(HttpResponseMessage response, CancellationToken ct)
        {
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            var buffer = new byte[MaxAnswerBytes + 1];
            var read = 0;
            int n;
            while (read < buffer.Length && (n = await stream.ReadAsync(buffer.AsMemory(read, buffer.Length - read), ct)) > 0) read += n;
            return read > MaxAnswerBytes ? null : Encoding.UTF8.GetString(buffer, 0, read);
        }

        internal static bool IsHash(string? s) => s != null && s.Length == 64 && s.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
    }

    /// <summary>
    /// The operator's own Bitcoin Core node over its JSON-RPC interface (BtcNodeRpc=http://user:password@host:port in the
    /// config): getblockcount and getblockhash. A pruned node validates every block as a full one does.
    /// </summary>
    public sealed class BtcCoreRpcSource : IBtcValidatingSource
    {
        // Its own address, usually this machine: the client that follows no redirect, not the outside-service one.
        private static readonly HttpClient Http = CreateClient();
        private static HttpClient CreateClient() { var client = VerifiedXCore.Utilities.NodeHttp.NewClient(); client.Timeout = TimeSpan.FromSeconds(15); return client; }
        private readonly Uri _endpoint;
        private readonly AuthenticationHeaderValue? _auth;

        public string Name => $"{_endpoint.Host}:{_endpoint.Port} (own Bitcoin node)";

        private BtcCoreRpcSource(Uri endpoint, AuthenticationHeaderValue? auth)
        {
            _endpoint = endpoint;
            _auth = auth;
        }

        public static bool TryCreate(string? setting, out BtcCoreRpcSource? source)
        {
            source = null;
            if (!Uri.TryCreate(setting?.Trim(), UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)) return false;
            AuthenticationHeaderValue? auth = null;
            if (!string.IsNullOrEmpty(uri.UserInfo))
                auth = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(Uri.UnescapeDataString(uri.UserInfo))));
            source = new BtcCoreRpcSource(new UriBuilder(uri) { UserName = "", Password = "" }.Uri, auth);
            return true;
        }

        private async Task<Newtonsoft.Json.Linq.JToken?> CallAsync(string method, object[] args, CancellationToken ct)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, _endpoint)
            {
                Content = new StringContent(Newtonsoft.Json.JsonConvert.SerializeObject(new { jsonrpc = "1.0", id = "vfx", method, @params = args }), Encoding.UTF8, "text/plain"),
            };
            if (_auth != null) request.Headers.Authorization = _auth;
            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            var text = await BtcValidatingSources.ReadSmallAsync(response, ct);
            if (text == null) return null;
            return VerifiedXCore.Utilities.BoundedJson.Parse(text, VerifiedXCore.Bitcoin.FROST.FrostRequestBodyLimits.SmallShape);
        }

        public async Task<BtcMainChainAnswer?> MainChainAtAsync(long height, CancellationToken ct)
        {
            try
            {
                // getblockcount: {"result": <height>, "error": null}. getblockhash: {"result": "<hash>"}, or an error above the tip.
                var count = await CallAsync("getblockcount", Array.Empty<object>(), ct);
                if (count?["result"] is not Newtonsoft.Json.Linq.JValue { Type: Newtonsoft.Json.Linq.JTokenType.Integer } tipValue) return null;
                var tip = (long)tipValue;
                if (height > tip) return new BtcMainChainAnswer(tip, null);
                var hash = await CallAsync("getblockhash", new object[] { height }, ct);
                var hex = hash?["result"] is Newtonsoft.Json.Linq.JValue { Type: Newtonsoft.Json.Linq.JTokenType.String } hashValue ? (string?)hashValue : null;
                return BtcValidatingSources.IsHash(hex) ? new BtcMainChainAnswer(tip, hex) : null;
            }
            catch { return null; }
        }
    }
}
