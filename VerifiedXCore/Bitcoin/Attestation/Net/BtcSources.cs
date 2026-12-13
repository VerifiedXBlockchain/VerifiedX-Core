using System.Net;
using NBitcoin;
using NBitcoin.Protocol;

namespace VerifiedXCore.Bitcoin.Attestation.Net
{
    /// <summary>
    /// The node's view of Bitcoin that report building reads: the best header chain it follows and the blocks it has
    /// fetched and checked. A block that is not here yet is simply not here; nothing is ever built on a guess.
    /// </summary>
    public interface IBtcChainView
    {
        long TipHeight { get; }
        BtcHeader? HeaderAt(long height);
        /// <summary>The checked block at a height of the best chain; null when it has not been fetched yet (it is then queued).</summary>
        Block? BlockAt(long height);
    }

    /// <summary>
    /// A view that can be held still while it is read. A report is planned from many reads of headers and blocks; they
    /// must all be of one chain, and a view that follows Bitcoin on its own can move to another branch between two of them.
    /// </summary>
    public interface IBtcStableView : IBtcChainView
    {
        /// <summary>Runs <paramref name="read"/> with no header added to, or taken from, the view while it runs.</summary>
        T ReadStable<T>(Func<T> read);
    }

    /// <summary>Somewhere headers and blocks come from: a Bitcoin peer, or an explorer as a fallback. Never trusted (plan 2.3).</summary>
    public interface IBtcSource : IDisposable
    {
        string Name { get; }
        bool IsAlive { get; }
        /// <summary>Why the source's last answer was refused unread as a breach of its protocol; null when it kept to it.</summary>
        string? Offence => null;
        /// <summary>The headers that follow the newest of <paramref name="locator"/> the source knows, oldest first; null when it did not answer.</summary>
        Task<List<BtcHeader>?> GetHeadersAsync(IReadOnlyList<string> locator, CancellationToken ct);
        /// <summary>The block with this hash; null when the source did not deliver it.</summary>
        Task<Block?> GetBlockAsync(string hash, CancellationToken ct);
    }

    /// <summary>
    /// A fetched block proves itself against a header already validated (plan 2.3): it must carry that header, start
    /// with the only coinbase transaction, and its transactions must hash to the header's Merkle root. A copy that
    /// repeats transactions (which can keep the root unchanged) is refused. On a signet the block must also be signed
    /// by the network's challenge (BIP 325): there, proof of work is nearly free, and the signature is what makes a
    /// block one of the chain's, so a heavier chain anyone can make carries no block a deposit or spend is read from.
    /// </summary>
    public static class BtcBlockCheck
    {
        /// <summary>Null when <paramref name="block"/> is the block of <paramref name="header"/> on <paramref name="network"/>.</summary>
        public static string? Verify(Block? block, BtcHeader header, Network network)
        {
            if (block == null) return "no block";
            string headerHex;
            try { headerHex = Convert.ToHexString(block.Header.ToBytes()).ToLowerInvariant(); }
            catch (Exception ex) { return $"the block's header cannot be read: {ex.Message}"; }
            if (!string.Equals(headerHex, header.Hex, StringComparison.Ordinal)) return "the block does not carry the header asked for";
            if (block.Transactions.Count == 0) return "the block has no transactions";
            if (!block.Transactions[0].IsCoinBase) return "the block's first transaction is not a coinbase";

            var ids = new List<string>(block.Transactions.Count);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 0; i < block.Transactions.Count; i++)
            {
                var tx = block.Transactions[i];
                if (i > 0 && tx.IsCoinBase) return "the block has a second coinbase transaction";
                var id = tx.GetHash().ToString();
                if (!seen.Add(id)) return "the block repeats a transaction";
                // A block Bitcoin refuses is not held, so it is never reported: the chain would refuse the report.
                if (BtcTxRules.Refusal(tx) is { } refused) return $"transaction {id} is not valid Bitcoin: {refused}";
                ids.Add(id);
            }
            if (!string.Equals(BtcMerkle.RootOf(ids), header.MerkleRoot, StringComparison.Ordinal))
                return "the block's transactions do not hash to the header's Merkle root";

            if (network.Consensus.SignetChallenge != null && !SignetSolution.Verify(block, network, out var unsigned))
                return $"the block is not signed for {network.Name}: {unsigned}";
            return null;
        }
    }

    /// <summary>
    /// One Bitcoin peer, spoken to in Bitcoin's own peer protocol (plan 2.5): the handshake, "getheaders" and
    /// "getdata" for a block, exactly as a Bitcoin node asks its peers. Blocks are asked for without witness data:
    /// reports carry transactions that way, and the blocks are a third the size.
    /// </summary>
    public sealed class BtcPeerSource : IBtcSource
    {
        private readonly Node _node;
        private readonly SemaphoreSlim _oneAtATime = new(1, 1);

        /// <summary>The most headers one "headers" message carries in Bitcoin's peer protocol.</summary>
        public const int MaxHeadersPerMessage = 2000;

        public string Name { get; }
        public long StartHeight { get; }
        public bool IsAlive => _node.IsConnected;
        public string? Offence { get; private set; }

        private BtcPeerSource(Node node, IPEndPoint endpoint)
        {
            _node = node;
            Name = $"{endpoint} {node.PeerVersion?.UserAgent}";
            StartHeight = node.PeerVersion?.StartHeight ?? 0;
        }

        /// <summary>Connects and completes the handshake; null when the peer does not answer or does not serve blocks.</summary>
        public static BtcPeerSource? Connect(Network network, IPEndPoint endpoint, TimeSpan timeout)
        {
            Node? node = null;
            try
            {
                using var cts = new CancellationTokenSource(timeout);
                var parameters = new NodeConnectionParameters
                {
                    ConnectCancellation = cts.Token,
                    UserAgent = $"/VerifiedX:{Globals.MajorVer}.{Globals.MinorVer}.{Globals.RevisionVer}/",
                };
                node = Node.Connect(network, endpoint, parameters);
                node.VersionHandshake(cts.Token);
                // NODE_NETWORK (1) serves every block; NODE_NETWORK_LIMITED (1024) the last 288, which is all this needs.
                var services = (ulong)(node.PeerVersion?.Services ?? 0);
                if ((services & 1UL) == 0 && (services & 1024UL) == 0)
                {
                    node.Dispose();
                    return null;
                }
                return new BtcPeerSource(node, endpoint);
            }
            catch
            {
                try { node?.Dispose(); } catch { }
                return null;
            }
        }

        public async Task<List<BtcHeader>?> GetHeadersAsync(IReadOnlyList<string> locator, CancellationToken ct)
        {
            await _oneAtATime.WaitAsync(ct);
            try
            {
                var blockLocator = new BlockLocator();
                foreach (var hash in locator) blockLocator.Blocks.Add(uint256.Parse(hash));
                var payload = await AskAsync(new GetHeadersPayload(blockLocator), p => p as HeadersPayload, ct);
                // No Bitcoin node sends more in one message: a longer one is not converted, and its sender is not kept.
                if (payload.Headers.Count > MaxHeadersPerMessage)
                {
                    Offence = $"sent {payload.Headers.Count} headers in one message (at most {MaxHeadersPerMessage})";
                    try { _node.Dispose(); } catch { }
                    return null;
                }
                var headers = new List<BtcHeader>(payload.Headers.Count);
                foreach (var raw in payload.Headers)
                {
                    if (!BtcHeader.TryParse(Convert.ToHexString(raw.ToBytes()).ToLowerInvariant(), out var header) || header == null)
                        return null;
                    headers.Add(header);
                }
                return headers;
            }
            catch { return null; }
            finally { _oneAtATime.Release(); }
        }

        public async Task<Block?> GetBlockAsync(string hash, CancellationToken ct)
        {
            await _oneAtATime.WaitAsync(ct);
            try
            {
                var wanted = uint256.Parse(hash);
                return await AskAsync(new GetDataPayload(new InventoryVector(InventoryType.MSG_BLOCK, wanted)),
                    p => p is BlockPayload b && b.Object.GetHash() == wanted ? b.Object : null, ct);
            }
            catch { return null; }
            finally { _oneAtATime.Release(); }
        }

        /// <summary>
        /// Sends <paramref name="request"/> and waits for the first message <paramref name="answer"/> takes. Every other
        /// message the peer sends meanwhile is let go as it arrives: nothing but the answer is kept, however much else
        /// the peer sends while it is waited for.
        /// </summary>
        private async Task<T> AskAsync<T>(Payload request, Func<Payload, T?> answer, CancellationToken ct) where T : class
        {
            var answered = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            void Received(Node node, IncomingMessage message)
            {
                if (answered.Task.IsCompleted) return;
                try
                {
                    if (answer(message.Message.Payload) is { } found) answered.TrySetResult(found);
                }
                catch (Exception ex) { answered.TrySetException(ex); }
            }
            void StateChanged(Node node, NodeState oldState)
            {
                if (!node.IsConnected) answered.TrySetException(new InvalidOperationException("the peer disconnected"));
            }

            _node.MessageReceived += Received;
            _node.StateChanged += StateChanged;
            try
            {
                if (!_node.IsConnected) throw new InvalidOperationException("the peer is not connected");
                using var cancelled = ct.Register(() => answered.TrySetCanceled(ct));
                // Not waited for: a peer that stops reading must not hold the request past its time.
                _ = _node.SendMessageAsync(request).ContinueWith(sent => answered.TrySetException(sent.Exception!.GetBaseException()),
                    CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
                return await answered.Task;
            }
            finally
            {
                _node.MessageReceived -= Received;
                _node.StateChanged -= StateChanged;
            }
        }

        public void Dispose()
        {
            try { _node.Dispose(); } catch { }
        }
    }

    /// <summary>What one validator asks another for: the headers after the newest of these hashes it holds.</summary>
    public sealed class BtcHeadersRequest
    {
        public List<string>? Locator { get; set; }
    }

    /// <summary>
    /// Another validator, asked for the Bitcoin headers it follows (POST /frost/btcreport/headers).
    ///
    /// A validator learns of Bitcoin from a handful of Bitcoin peers. Whoever controls all of them (its DNS answers,
    /// its network path) decides which chain it sees, and a chain shown to two thirds of the signers is the chain
    /// that gets reported. Headers need no trust: each proves the work that went into it, and the node follows the
    /// branch with the most. So validators also ask each other, and a validator cut off from Bitcoin still learns of
    /// the heaviest chain any validator it reaches has seen; it then offers its signature for nothing that is not on
    /// that chain. No validator is asked more than another, none is believed, and nothing here is a list of trusted
    /// servers: what is served is checked exactly as what a Bitcoin peer serves.
    ///
    /// Headers only. A validator that cannot fetch a block of the heavier chain waits for it; it does not sign.
    /// </summary>
    public sealed class BtcValidatorSource : IBtcSource
    {
        /// <summary>Headers in one answer.</summary>
        public const int MaxHeadersPerAnswer = 200;
        /// <summary>Hashes in one request.</summary>
        public const int MaxLocatorHashes = 64;
        /// <summary>The most bytes of an answer read: a full answer of hex headers and its JSON. Nothing past this is read.</summary>
        public const int MaxAnswerBytes = MaxHeadersPerAnswer * BtcHeader.Size * 2 + 4096;
        private static readonly HttpClient Http = VerifiedXCore.Bitcoin.FROST.FrostPeerHttp.ForShortRequests(TimeSpan.FromSeconds(8));
        private readonly string _url;

        public string Name { get; }
        public bool IsAlive => true;

        public BtcValidatorSource(string validatorAddress, string ip, int port)
        {
            Name = $"validator {validatorAddress}";
            _url = $"http://{ip.Replace("::ffff:", "")}:{port}/frost/btcreport/headers";
        }

        private sealed class Answer
        {
            public bool Success { get; set; }
            public List<string>? Headers { get; set; }
        }

        public async Task<List<BtcHeader>?> GetHeadersAsync(IReadOnlyList<string> locator, CancellationToken ct)
        {
            try
            {
                var body = Newtonsoft.Json.JsonConvert.SerializeObject(new BtcHeadersRequest { Locator = locator.Take(MaxLocatorHashes).ToList() });
                using var content = new StringContent(body, System.Text.Encoding.UTF8, "application/json");
                using var request = new HttpRequestMessage(HttpMethod.Post, _url) { Content = content };
                // The answer is read only as far as a full answer goes: a validator that streams more is not read on
                // (the client's own limit is 2 GB, and all of it was held before its size was looked at).
                using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
                if (!response.IsSuccessStatusCode) return null;
                var text = await ReadBoundedAsync(response.Content, MaxAnswerBytes, ct);
                if (text == null) return null;
                var answer = Newtonsoft.Json.JsonConvert.DeserializeObject<Answer>(text);
                if (answer?.Success != true || answer.Headers == null || answer.Headers.Count > MaxHeadersPerAnswer) return null;
                var headers = new List<BtcHeader>(answer.Headers.Count);
                foreach (var hex in answer.Headers)
                {
                    if (!BtcHeader.TryParse(hex, out var header) || header == null) return null;
                    headers.Add(header);
                }
                return headers;
            }
            catch { return null; }
        }

        /// <summary>The body as text, or null when it is longer than <paramref name="maxBytes"/> (only that much plus one byte is read).</summary>
        internal static async Task<string?> ReadBoundedAsync(HttpContent content, int maxBytes, CancellationToken ct)
        {
            if (content.Headers.ContentLength is long declared && declared > maxBytes) return null;
            await using var stream = await content.ReadAsStreamAsync(ct);
            var buffer = new byte[maxBytes + 1];
            var read = 0;
            while (read < buffer.Length)
            {
                var n = await stream.ReadAsync(buffer.AsMemory(read, buffer.Length - read), ct);
                if (n == 0) break;
                read += n;
            }
            return read > maxBytes ? null : System.Text.Encoding.UTF8.GetString(buffer, 0, read);
        }

        public Task<Block?> GetBlockAsync(string hash, CancellationToken ct) => Task.FromResult<Block?>(null);

        public void Dispose() { }
    }

    /// <summary>
    /// A block explorer speaking the Esplora API (mempool.space, blockstream.info), used only when no peer delivers.
    /// What it returns is checked like anything a peer returns. An explorer runs a validating Bitcoin node, so it is also
    /// asked which block is on its main chain at a height (<see cref="IBtcValidatingSource"/>).
    /// </summary>
    public sealed class BtcEsploraSource : IBtcSource, IBtcValidatingSource
    {
        private static readonly HttpClient Http = new(VerifiedXCore.Utilities.NodeHttp.NewOutsideServiceHandler()) { Timeout = TimeSpan.FromSeconds(45) };
        private readonly string _baseUrl;
        private readonly Network _network;

        public string Name => _baseUrl;
        public bool IsAlive => true;

        public BtcEsploraSource(string baseUrl, Network network)
        {
            _baseUrl = baseUrl.TrimEnd('/');
            _network = network;
        }

        /// <summary>The explorers for a network: the public ones on mainnet, the signet's own on the VFX signet.</summary>
        public static List<BtcEsploraSource> For(Network network) =>
            network == Network.Main
                ? new List<BtcEsploraSource> { new("https://mempool.space/api", network), new("https://blockstream.info/api", network) }
                : network == Network.TestNet4
                    ? new List<BtcEsploraSource> { new("https://mempool.space/testnet4/api", network) }
                    : new List<BtcEsploraSource> { new(VfxSignet.EsploraUrl, network) };

        /// <summary>A few headers at a time: enough for a fallback, never the bulk of a sync.</summary>
        public const int HeadersPerCall = 12;

        public async Task<List<BtcHeader>?> GetHeadersAsync(IReadOnlyList<string> locator, CancellationToken ct)
        {
            try
            {
                foreach (var hash in locator)
                {
                    using var status = await Http.GetAsync($"{_baseUrl}/block/{hash}/status", ct);
                    if (!status.IsSuccessStatusCode) continue;
                    var json = Newtonsoft.Json.Linq.JObject.Parse(await status.Content.ReadAsStringAsync(ct));
                    if (json.Value<bool?>("in_best_chain") != true) continue;
                    var height = json.Value<long>("height");

                    var headers = new List<BtcHeader>();
                    for (var h = height + 1; h <= height + HeadersPerCall; h++)
                    {
                        using var atHeight = await Http.GetAsync($"{_baseUrl}/block-height/{h}", ct);
                        if (!atHeight.IsSuccessStatusCode) break; // past the tip
                        var nextHash = (await atHeight.Content.ReadAsStringAsync(ct)).Trim();
                        var hex = (await Http.GetStringAsync($"{_baseUrl}/block/{nextHash}/header", ct)).Trim().ToLowerInvariant();
                        if (!BtcHeader.TryParse(hex, out var header) || header == null) return null;
                        headers.Add(header);
                    }
                    return headers;
                }
                return null;
            }
            catch { return null; }
        }

        /// <summary>Its tip (GET /blocks/tip/height) and its main chain's block at <paramref name="height"/> (GET /block-height/{height}).</summary>
        public async Task<BtcMainChainAnswer?> MainChainAtAsync(long height, CancellationToken ct)
        {
            try
            {
                using var tipAnswer = await Http.GetAsync($"{_baseUrl}/blocks/tip/height", HttpCompletionOption.ResponseHeadersRead, ct);
                if (!tipAnswer.IsSuccessStatusCode || !long.TryParse((await BtcValidatingSources.ReadSmallAsync(tipAnswer, ct))?.Trim(), out var tip)) return null;
                if (height > tip) return new BtcMainChainAnswer(tip, null);
                using var atHeight = await Http.GetAsync($"{_baseUrl}/block-height/{height}", HttpCompletionOption.ResponseHeadersRead, ct);
                if (!atHeight.IsSuccessStatusCode) return null;
                var hash = (await BtcValidatingSources.ReadSmallAsync(atHeight, ct))?.Trim().ToLowerInvariant();
                return BtcValidatingSources.IsHash(hash) ? new BtcMainChainAnswer(tip, hash) : null;
            }
            catch { return null; }
        }

        public async Task<Block?> GetBlockAsync(string hash, CancellationToken ct)
        {
            try
            {
                var bytes = await Http.GetByteArrayAsync($"{_baseUrl}/block/{hash}/raw", ct);
                var block = Block.Load(bytes, _network);
                // Explorers serve the block with witness data; the rest of the node holds blocks without it.
                var stripped = block.WithOptions(TransactionOptions.None);
                return stripped;
            }
            catch { return null; }
        }

        public void Dispose() { }
    }
}
