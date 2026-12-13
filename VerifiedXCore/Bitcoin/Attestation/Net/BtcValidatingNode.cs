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

    /// <summary>The operator's own validating Bitcoin node: asked as any validating node is, once it is found usable.</summary>
    public interface IBtcOwnNode : IBtcValidatingSource
    {
        /// <summary>
        /// Why it cannot be used yet, or null when it can: it does not answer, its block at the checkpoint height is not this
        /// network's (<paramref name="checkpointHash"/>), or it is still on its first sync.
        /// </summary>
        Task<string?> ProblemAsync(long checkpointHeight, string checkpointHash, CancellationToken ct);
    }

    /// <summary>Whether this validator has its own validating Bitcoin node: none configured, configured but not usable, or working.</summary>
    public enum BtcOwnNodeState { None, Unusable, Working }

    /// <summary>
    /// A signer without its own validating Bitcoin node takes the public explorers' word on which blocks Bitcoin accepts, and
    /// one lying explorer then stops its reports. Signers are to run their own (a pruned Bitcoin Core node is enough). Until
    /// <see cref="Globals.BtcOwnNodeRequiredHeight"/> one without a working node is warned and asks the explorers; from it, it
    /// asks nobody and signs no report until it has one. Signer behaviour, not a rule of the chain: the height only makes
    /// every validator switch at once.
    /// </summary>
    public static class BtcOwnNode
    {
        public static bool Required(long vfxHeight) => vfxHeight >= Globals.BtcOwnNodeRequiredHeight;

        /// <summary>The operator's node from BtcNodeRpc=, or null when none is set (or it is not an http(s) URL).</summary>
        public static IBtcOwnNode? Configured() =>
            !string.IsNullOrWhiteSpace(Globals.BtcNodeRpc) && BtcCoreRpcSource.TryCreate(Globals.BtcNodeRpc, out var own) ? own : null;

        /// <summary>What the operator is told about its own node at the block at <paramref name="vfxHeight"/>; null when it is working.</summary>
        public static string? Warning(BtcOwnNodeState state, string? problem, long vfxHeight)
        {
            if (state == BtcOwnNodeState.Working) return null;
            var why = state == BtcOwnNodeState.None
                ? "this validator has no own Bitcoin node configured (BtcNodeRpc=)"
                : $"this validator's own Bitcoin node (BtcNodeRpc=) cannot be used: {problem}";
            if (Required(vfxHeight)) return $"{why}. It signs no Bitcoin report until it has a working one (see BtcNodeRpc in ConfigSetup.md).";
            var from = Globals.BtcOwnNodeRequiredHeight == long.MaxValue ? "a coming release" : $"block {Globals.BtcOwnNodeRequiredHeight}";
            return $"{why}. It takes the public explorers' word on which Bitcoin blocks are valid; from {from} a report signer needs its own Bitcoin node (a pruned Bitcoin Core node is enough; see BtcNodeRpc in ConfigSetup.md).";
        }
    }

    public static class BtcValidatingSources
    {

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
    public sealed class BtcCoreRpcSource : IBtcOwnNode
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

        /// <summary>getblockchaininfo (not on its first sync) and getblockhash at the checkpoint height (this network's block).</summary>
        public async Task<string?> ProblemAsync(long checkpointHeight, string checkpointHash, CancellationToken ct)
        {
            try
            {
                var info = await CallAsync("getblockchaininfo", Array.Empty<object>(), ct);
                if (info?["result"] is not Newtonsoft.Json.Linq.JObject result)
                    return $"{Name} does not answer getblockchaininfo (its address, the credentials, or rpcallowip/rpcbind)";
                if (result["initialblockdownload"] is Newtonsoft.Json.Linq.JValue { Type: Newtonsoft.Json.Linq.JTokenType.Boolean } syncing && (bool)syncing)
                    return $"{Name} is still on its first sync (initial block download)";
                var at = await CallAsync("getblockhash", new object[] { checkpointHeight }, ct);
                var hash = at?["result"] is Newtonsoft.Json.Linq.JValue { Type: Newtonsoft.Json.Linq.JTokenType.String } value ? (string?)value : null;
                if (!string.Equals(hash, checkpointHash, StringComparison.Ordinal))
                    return $"{Name} has {(hash == null ? "no block" : $"block {hash}")} at height {checkpointHeight}, not this network's {checkpointHash}: a node of another network";
                return null;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return $"{Name} did not answer in time"; }
            catch (OperationCanceledException) { throw; }
            catch { return $"{Name} does not answer (its address, the credentials, or rpcallowip/rpcbind)"; }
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
