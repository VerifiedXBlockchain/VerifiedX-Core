using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using NBitcoin;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Bitcoin.Attestation.Net
{
    /// <summary>
    /// The Bitcoin side of a signing validator (plan 2.5): a handful of Bitcoin peers found through the DNS seeds, the
    /// header chain they serve from the checkpoint on, and the recent blocks of that chain, each checked against its
    /// header before it is kept. No second process and no third party; an explorer is asked only when no peer delivers.
    ///
    /// Only validators that sign reports run this. Every other node judges a report from the report itself.
    /// </summary>
    public sealed class BtcLightClient : IBtcStableView, IDisposable
    {
        /// <summary>
        /// Peers kept connected, as many as a Bitcoin node keeps outbound. Each one is a few kilobytes a minute, and
        /// one honest peer among them is enough to learn of the heaviest chain. Peers are taken from different
        /// networks (the first two bytes of the address) while there are such to take, so that one hosting provider
        /// is not all of them.
        /// </summary>
        public const int TargetPeers = 8;
        /// <summary>Other validators asked for their headers in one round (see <see cref="BtcValidatorSource"/>).</summary>
        public const int ValidatorsAskedPerRound = 3;
        /// <summary>Seconds between rounds of asking other validators.</summary>
        public const int ValidatorRoundSeconds = 30;
        /// <summary>
        /// This long without a new header is not what Bitcoin looks like (ninety minutes without a block happens a
        /// few times a year): the explorers are then asked as well, as one more source to be checked like the others.
        /// </summary>
        public const int StaleTipSeconds = 90 * 60;
        /// <summary>
        /// The most headers of a branch that does not yet outweigh the best chain kept while one source is asked for
        /// more of it: sixty full validator answers, about a megabyte, for one source's turn only.
        /// </summary>
        public const int MaxPendingBranchHeaders = 12_000;
        /// <summary>
        /// Seconds after which no further request starts in one source's turn of a header pass. With the last request's
        /// own 30 seconds, a turn ends within a minute and a half, and the next source is asked; what was not served yet
        /// is asked for on the next pass.
        /// </summary>
        public const int HeaderTurnSeconds = 60;
        /// <summary>
        /// A turn cut short while it was still moving on leaves where it got to (the branch so far, or the held header
        /// to ask on from) for that source's next turn, so a slow source delays what it shows rather than never showing
        /// it. At most this many headers of a branch are left, by at most <see cref="MaxResumedSources"/> sources, for at
        /// most <see cref="ResumeMinutes"/>: about a megabyte each.
        /// </summary>
        public const int MaxResumedBranchHeaders = 2_000;
        public const int MaxResumedSources = 16;
        public const int ResumeMinutes = 30;
        /// <summary>Tests shorten these.</summary>
        internal TimeSpan StaleAfter = TimeSpan.FromSeconds(StaleTipSeconds);
        internal TimeSpan ValidatorRound = TimeSpan.FromSeconds(ValidatorRoundSeconds);
        internal TimeSpan HeaderTurn = TimeSpan.FromSeconds(HeaderTurnSeconds);

        /// <summary>Where a source's turn was cut short, by source name (see <see cref="MaxResumedBranchHeaders"/>).</summary>
        private sealed record ResumePoint(List<BtcHeader>? Branch, string? AskOnFrom, long HeldUpTo, DateTime At);
        private readonly ConcurrentDictionary<string, ResumePoint> _resume = new(StringComparer.Ordinal);
        private readonly DateTime _createdAt = DateTime.UtcNow;
        /// <summary>
        /// Blocks kept on disk below the tip: two quiet ranges, which is everything report building can ask for again
        /// (the unreported range and the look-back of a newly created vault), plus a margin. About 300 MB on mainnet.
        /// </summary>
        public const int KeepBlocks = 2 * BtcAttestRules.QuietBlocks + 32;
        private const int BlocksInMemory = 6;

        private static readonly string[] MainnetSeeds =
        {
            "seed.bitcoin.sipa.be", "dnsseed.bluematt.me", "seed.bitcoin.sprovoost.nl", "dnsseed.emzy.de",
            "seed.bitcoin.wiz.biz", "seed.btc.petertodd.net", "seed.mainnet.achownodes.xyz", "dnsseed.bitcoin.dashjr.org",
        };
        // The bundled NBitcoin knows testnet4's port and message start but carries no DNS seeds for it.
        private static readonly string[] Testnet4Seeds = { "seed.testnet4.bitcoin.sprovoost.nl", "seed.testnet4.wiz.biz" };

        private readonly Network _network;
        private readonly BtcHeaderChain _chain;
        private readonly string _blockDir;
        private readonly Func<Network, IPEndPoint, IBtcSource?> _connect;
        private readonly Func<CancellationToken, Task<List<IPEndPoint>>> _discover;
        private readonly List<IBtcSource> _fallbacks;
        private readonly Func<List<IBtcSource>> _validators;
        /// <summary>The public explorers, asked which blocks Bitcoin accepts while this validator has no working node of its own (see <see cref="ConfirmAsync"/>).</summary>
        private readonly List<IBtcValidatingSource>? _explorers;
        /// <summary>The operator's own validating node (BtcNodeRpc), asked alone once it is found usable.</summary>
        private readonly IBtcOwnNode? _ownNode;
        /// <summary>Whether validating nodes are asked at all: not when a test supplies its own peers and nothing else.</summary>
        private readonly bool _validates;
        private DateTime _ownNodeCheckedAt = DateTime.MinValue;
        /// <summary>How often a working own node is checked again, and a node that could not be used is tried again.</summary>
        internal TimeSpan OwnNodeRecheck = TimeSpan.FromMinutes(10), OwnNodeRetry = TimeSpan.FromMinutes(1);
        /// <summary>The operator's own Bitcoin node as last checked (<see cref="BtcOwnNode"/>).</summary>
        public BtcOwnNodeState OwnNodeState { get; private set; }
        public string? OwnNodeProblem { get; private set; }
        /// <summary>The highest block of the best chain a validating node holds on its main chain, with its hash: it and every block below it are valid Bitcoin.</summary>
        private sealed record Mark(long Height, string Hash);
        /// <summary>
        /// The confirmed block and the <see cref="MarksKept"/> - 1 before it, newest first (a confirmed block's ancestors are
        /// confirmed with it). The highest still on the best chain counts: a block orphaned at the tip leaves the one before it
        /// confirmed, rather than everything back to the checkpoint. Replaced whole, under the view lock, so a plan holding the
        /// view still sees one value throughout.
        /// </summary>
        private volatile Mark[] _confirmed = Array.Empty<Mark>();
        /// <summary>Whether the confirmations above came from the operator's own node (else from the explorers).</summary>
        private volatile bool _confirmedByOwnNode;
        /// <summary>
        /// Whether what the explorers confirmed still counts: not once the own node works (it alone judges), nor from the height
        /// a working own node is required. Changed under the view lock, as the confirmations are.
        /// </summary>
        private volatile bool _explorerWordCounts = true;
        private const int MarksKept = 16;
        private DateTime _validatingAskedAt = DateTime.MinValue;
        /// <summary>How long a block a validating node refuses is kept out of the best chain before it is asked about again.</summary>
        public static readonly TimeSpan RefuseFor = TimeSpan.FromHours(1);
        /// <summary>Seconds between asks of the validating nodes while the best chain is ahead of what they confirmed.</summary>
        internal TimeSpan ValidatingRound = TimeSpan.FromSeconds(10);
        private DateTime _validatorsAskedAt = DateTime.MinValue;
        private DateTime _fallbacksAskedAt = DateTime.MinValue;
        private readonly List<IBtcSource> _peers = new();
        private readonly object _peerLock = new();
        private readonly ConcurrentDictionary<string, DateTime> _avoidUntil = new();
        private readonly ConcurrentDictionary<long, byte> _wanted = new();
        private readonly LinkedList<(string Hash, Block Block)> _recent = new();
        private readonly object _recentLock = new();
        private List<IPEndPoint> _candidates = new();
        private DateTime _candidatesAt = DateTime.MinValue;

        /// <summary>
        /// Held while headers are added to the chain, and by a reader that needs every one of its reads to be of one chain
        /// (<see cref="ReadStable"/>). The waits on the network are outside it.
        /// </summary>
        private readonly object _viewLock = new();

        public T ReadStable<T>(Func<T> read) { lock (_viewLock) return read(); }

        public BtcHeaderChain Chain => _chain;
        /// <summary>
        /// What report building reads (IBtcChainView) is the best chain as far as a validating Bitcoin node confirms it: its tip,
        /// its headers and its blocks go no higher (<see cref="ConfirmedThrough"/>). A report carries its headers and the blocks
        /// it reads, and is signed; none of them is one Bitcoin refuses. <see cref="Chain"/> is the whole best chain.
        /// </summary>
        public long TipHeight => Math.Min(_chain.TipHeight, ConfirmedThrough);
        public BtcHeader? HeaderAt(long height) => height <= ConfirmedThrough ? _chain.At(height) : null;

        /// <summary>
        /// The height through which the best chain is confirmed by a validating Bitcoin node: the checkpoint at least (its
        /// headers are compiled in), the whole chain when no validating node is asked (a test's own sources).
        /// </summary>
        public long ConfirmedThrough
        {
            get
            {
                if (!_validates) return long.MaxValue;
                if (!_confirmedByOwnNode && !_explorerWordCounts) return _chain.CheckpointHeight;
                foreach (var mark in _confirmed)
                    if (_chain.At(mark.Height)?.Hash == mark.Hash) return Math.Max(mark.Height, _chain.CheckpointHeight);
                return _chain.CheckpointHeight;
            }
        }
        public int PeerCount { get { lock (_peerLock) return _peers.Count(p => p.IsAlive); } }
        public string? LastProblem { get; private set; }
        public DateTime LastHeaderAtUtc { get; private set; }

        /// <param name="connect">How a peer is reached (tests supply their own); the Bitcoin peer protocol by default.</param>
        /// <param name="discover">Where peer addresses come from; the DNS seeds by default.</param>
        /// <param name="fallbacks">Sources asked when no peer delivers; the public explorers by default.</param>
        /// <param name="validators">The other validators asked for their headers this round; a few of the active ones, at random, by default.</param>
        /// <param name="validating">The explorers asked which blocks Bitcoin accepts while there is no working own node; the public ones by default, none when a test supplies its own peers.</param>
        /// <param name="ownNode">The operator's own validating node; the one BtcNodeRpc names by default, none when a test supplies its own peers.</param>
        public BtcLightClient(Network network, BtcHeaderChain chain, string blockDir,
            Func<Network, IPEndPoint, IBtcSource?>? connect = null, Func<CancellationToken, Task<List<IPEndPoint>>>? discover = null,
            List<IBtcSource>? fallbacks = null, Func<List<IBtcSource>>? validators = null, List<IBtcValidatingSource>? validating = null,
            IBtcOwnNode? ownNode = null)
        {
            _explorers = validating ?? (connect == null ? BtcEsploraSource.For(network).Cast<IBtcValidatingSource>().ToList() : null);
            _ownNode = ownNode ?? (connect == null ? BtcOwnNode.Configured() : null);
            _validates = _explorers != null || _ownNode != null;
            OwnNodeState = _ownNode == null ? BtcOwnNodeState.None : BtcOwnNodeState.Unusable;
            OwnNodeProblem = _ownNode == null ? null : "not checked yet";
            _validators = validators ?? (connect == null && AsksValidators(network) ? SomeActiveValidators : () => new List<IBtcSource>());
            _network = network;
            _chain = chain;
            _blockDir = blockDir;
            _connect = connect ?? ((net, endpoint) => BtcPeerSource.Connect(net, endpoint, TimeSpan.FromSeconds(10)));
            _discover = discover ?? DiscoverFromSeedsAsync;
            _fallbacks = fallbacks ?? BtcEsploraSource.For(network).Cast<IBtcSource>().ToList();
            Directory.CreateDirectory(_blockDir);
        }

        private bool IsPeer(IBtcSource source)
        {
            lock (_peerLock) return _peers.Contains(source);
        }

        /// <summary>
        /// Whether other validators are asked for their headers. Not on a signet: there a header costs a second of CPU
        /// and only the signer's blocks are real, so a validator could hand out a heavier forged branch in seconds and
        /// the attested chain would follow it (rewinding deposits). On the VFX signet headers come only from its own
        /// bitcoinds (the seeds) and its own explorer.
        /// </summary>
        internal static bool AsksValidators(Network network) => network.Consensus.SignetChallenge == null;

        /// <summary>A few of the active validators other than this one, chosen anew every round.</summary>
        private static List<IBtcSource> SomeActiveValidators()
        {
            try
            {
                var tip = Globals.LastBlock?.Height ?? 0;
                var random = new Random();
                return VerifiedXCore.Bitcoin.Services.VBTCValidatorRegistry.GetActiveValidatorsAt(tip)
                    .Where(v => !string.IsNullOrEmpty(v.IPAddress) && v.ValidatorAddress != Globals.ValidatorAddress)
                    .OrderBy(_ => random.Next())
                    .Take(ValidatorsAskedPerRound)
                    .Select(v => (IBtcSource)new BtcValidatorSource(v.ValidatorAddress, v.IPAddress, Globals.FrostValidatorPort))
                    .ToList();
            }
            catch { return new List<IBtcSource>(); }
        }

        /// <summary>The network an address is in, as far as peer choice goes: the first 16 bits of an IPv4 address, the first 32 of an IPv6 one.</summary>
        internal static string NetworkGroup(string endpoint)
        {
            var host = endpoint.Split(' ')[0];
            if (IPEndPoint.TryParse(host, out var ep)) return VerifiedXCore.Utilities.RemoteIp.Group(ep.Address, 16, 32)!;
            return IPAddress.TryParse(host.Trim('[', ']'), out var ip) ? VerifiedXCore.Utilities.RemoteIp.Group(ip, 16, 32)! : host;
        }

        private async Task<List<IPEndPoint>> DiscoverFromSeedsAsync(CancellationToken ct)
        {
            var found = new List<IPEndPoint>();
            foreach (var seed in _network == Network.Main ? MainnetSeeds : _network == Network.TestNet4 ? Testnet4Seeds : VfxSignet.Hosts)
            {
                try
                {
                    foreach (var ip in await Dns.GetHostAddressesAsync(seed, ct))
                        if (ip.AddressFamily == AddressFamily.InterNetwork)
                            found.Add(new IPEndPoint(ip, _network.DefaultPort));
                }
                catch { }
            }
            // The addresses compiled into the library, for a node whose DNS is filtered.
            try { found.AddRange(_network.SeedNodes.Select(s => s.Endpoint).OfType<IPEndPoint>().Where(e => e.AddressFamily == AddressFamily.InterNetwork)); } catch { }
            return found;
        }

        // ── Blocks ──────────────────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// The block at a height of the best chain, from memory or disk, checked against its header. Null when it has
        /// not been fetched; the height is then queued for the next pass of <see cref="RunOnceAsync"/>.
        /// </summary>
        public Block? BlockAt(long height)
        {
            var header = _chain.At(height);
            if (header == null) return null;
            if (height > ConfirmedThrough)
            {
                _wanted[height] = 0; // fetched meanwhile; read once a validating node confirms it
                return null;
            }

            lock (_recentLock)
            {
                for (var node = _recent.First; node != null; node = node.Next)
                    if (node.Value.Hash == header.Hash)
                    {
                        _recent.Remove(node);
                        _recent.AddFirst(node);
                        return node.Value.Block;
                    }
            }

            var path = PathOf(height, header.Hash);
            if (File.Exists(path))
            {
                try
                {
                    var block = Block.Load(File.ReadAllBytes(path), _network);
                    if (BtcBlockCheck.Verify(block, header, _network) == null)
                    {
                        Remember(header.Hash, block);
                        return block;
                    }
                }
                catch { }
                try { File.Delete(path); } catch { } // a damaged file: fetch it again
            }

            _wanted[height] = 0;
            return null;
        }

        private string PathOf(long height, string hash) => Path.Combine(_blockDir, $"{height}_{hash}.blk");

        private void Remember(string hash, Block block)
        {
            lock (_recentLock)
            {
                _recent.AddFirst((hash, block));
                while (_recent.Count > BlocksInMemory) _recent.RemoveLast();
            }
        }

        // ── One pass: peers, headers, wanted blocks, pruning ────────────────────────────────────────────────

        public async Task RunOnceAsync(CancellationToken ct)
        {
            await EnsurePeersAsync(ct);
            await SyncHeadersAsync(ct);
            await ConfirmAsync(ct);
            await FetchWantedAsync(ct);
            Prune();
        }

        private List<IBtcSource> LivePeers()
        {
            lock (_peerLock)
            {
                foreach (var dead in _peers.Where(p => !p.IsAlive).ToList())
                {
                    _peers.Remove(dead);
                    try { dead.Dispose(); } catch { }
                }
                return _peers.ToList();
            }
        }

        private readonly System.Collections.Concurrent.ConcurrentDictionary<IBtcSource, int> _blockMisses = new();

        // ── Validation: which blocks Bitcoin accepts ────────────────────────────────────────────────────────

        /// <summary>
        /// Asks the validating nodes (<see cref="IBtcValidatingSource"/>) how far each holds the best chain on its main chain:
        /// the highest height at which its block is this node's (a block's hash fixes every block before it). Report building
        /// reads as far as one of them holds it, and no higher than where any of them holds another block with blocks past it:
        /// two that disagree confirm nothing past where they part (one that holds another block only at its own tip is behind,
        /// or stuck on a block Bitcoin left, and is taken as not holding anything higher). One that disagrees and then stops
        /// answering before the parting is found confirms nothing past where the search had got. When every one answered, one
        /// holds another block at a height it has gone <see cref="BtcAttestRules.Depth"/> blocks past, and none holds this node's
        /// block there, that block is not valid Bitcoin as far as this node can learn: it is kept out of the best chain for
        /// <see cref="RefuseFor"/>, and the best chain becomes the one with the most work without it, as a Bitcoin node's does.
        /// When none answers nothing more is confirmed, and reports wait.
        /// </summary>
        internal async Task ConfirmAsync(CancellationToken ct)
        {
            if (!_validates) return;
            await CheckOwnNodeAsync(ct);
            var vfxHeight = (Globals.LastBlock?.Height ?? 0) + 1;
            var explorerWordCounts = OwnNodeState != BtcOwnNodeState.Working && !BtcOwnNode.Required(vfxHeight);
            if (explorerWordCounts != _explorerWordCounts)
            {
                lock (_viewLock) _explorerWordCounts = explorerWordCounts;
                _validatingAskedAt = DateTime.MinValue; // what is read now is asked about at once
            }
            var tip = _chain.TipHeight;
            if (ConfirmedThrough >= tip || DateTime.UtcNow - _validatingAskedAt < ValidatingRound) return;
            _validatingAskedAt = DateTime.UtcNow;

            long held = -1, cap = long.MaxValue;
            (long Height, string Hash, string By)? refuse = null;
            // A working own node is asked alone. Without one the explorers are, until a working own node is required.
            var sources = OwnNodeState == BtcOwnNodeState.Working ? new List<IBtcValidatingSource> { _ownNode! }
                : BtcOwnNode.Required(vfxHeight) ? new List<IBtcValidatingSource>()
                : _explorers ?? new List<IBtcValidatingSource>();
            if (sources.Count == 0)
            {
                LastProblem = BtcOwnNode.Warning(OwnNodeState, OwnNodeProblem, vfxHeight) ?? "no validating Bitcoin node to ask";
                return;
            }
            var answered = false;
            var answeredAll = true;
            foreach (var source in sources)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(60));
                Held? found;
                try { found = await HeldByAsync(source, tip, timeout.Token); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { found = null; }
                if (found is not { } f)
                {
                    answeredAll = false;
                    continue;
                }
                if (f.Unsure) answeredAll = false;
                answered = true;
                held = Math.Max(held, f.Height);
                if (f.PartsAt is long parts)
                {
                    // A node that holds another block at its own tip and nothing past it is behind or stuck on a block Bitcoin
                    // left: it holds this chain as far as the two share, and says nothing above. One with blocks past the
                    // parting holds another chain there, and nothing past the parting is confirmed while it does.
                    if (f.SourceTip > parts) cap = Math.Min(cap, parts - 1);
                    if (f.Searched && f.SourceTip >= parts + BtcAttestRules.Depth && (refuse == null || parts < refuse.Value.Height) && _chain.At(parts) is { } ours)
                        refuse = (parts, ours.Hash, source.Name);
                }
                else if (f.Unsure) cap = Math.Min(cap, f.Height);
            }
            // Refused only when every validating node answered and none holds the block: one that did not answer this round
            // may hold it, and the cap above already keeps the block out of every report meanwhile.
            if (refuse is { } r && held < r.Height && answeredAll)
            {
                lock (_viewLock) _chain.Refuse(r.Hash, DateTime.UtcNow + RefuseFor);
                LastProblem = $"Bitcoin block {r.Height} {r.Hash} is not on the main chain of the validating node {r.By}; it is not followed";
                ErrorLogUtility.LogError(LastProblem, "BtcLightClient.ConfirmAsync()");
                return;
            }
            if (!answered)
            {
                LastProblem = $"no validating Bitcoin node answered; reports wait at Bitcoin block {ConfirmedThrough}";
                return;
            }
            // What this round confirms replaces what earlier rounds did, lower as well as higher: a block a node now disputes is
            // not read on the strength of an earlier answer.
            var through = Math.Min(held, cap);
            var marks = new List<Mark>(MarksKept);
            for (var h = through; h > _chain.CheckpointHeight && marks.Count < MarksKept && _chain.At(h) is { } at; h--) marks.Add(new Mark(h, at.Hash));
            lock (_viewLock) (_confirmed, _confirmedByOwnNode) = (marks.ToArray(), OwnNodeState == BtcOwnNodeState.Working);
        }

        /// <summary>
        /// Checks the operator's own node (<see cref="IBtcOwnNode.ProblemAsync"/>): again every <see cref="OwnNodeRecheck"/> while it
        /// works, every <see cref="OwnNodeRetry"/> while it cannot be used. A change is logged.
        /// </summary>
        private async Task CheckOwnNodeAsync(CancellationToken ct)
        {
            if (_ownNode == null) return;
            if (DateTime.UtcNow - _ownNodeCheckedAt < (OwnNodeState == BtcOwnNodeState.Working ? OwnNodeRecheck : OwnNodeRetry)) return;
            _ownNodeCheckedAt = DateTime.UtcNow;
            var checkpoint = _chain.At(_chain.CheckpointHeight)!;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            string? problem;
            try { problem = await _ownNode.ProblemAsync(_chain.CheckpointHeight, checkpoint.Hash, timeout.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { problem = $"{_ownNode.Name} did not answer in time"; }
            var state = problem == null ? BtcOwnNodeState.Working : BtcOwnNodeState.Unusable;
            if (state != OwnNodeState || problem != OwnNodeProblem)
            {
                if (state == BtcOwnNodeState.Working) LogUtility.Log($"Own Bitcoin node {_ownNode.Name} is working; it alone is asked which Bitcoin blocks are valid.", "BtcLightClient.CheckOwnNodeAsync()");
                else
                {
                    ErrorLogUtility.LogError($"Own Bitcoin node cannot be used: {problem}", "BtcLightClient.CheckOwnNodeAsync()");
                    Console.WriteLine($"[Bitcoin] Own Bitcoin node (BtcNodeRpc=) cannot be used: {problem}");
                }
            }
            (OwnNodeState, OwnNodeProblem) = (state, problem);
        }

        /// <summary>
        /// How far one validating node holds the best chain: <see cref="Height"/> the highest height where both have the same block;
        /// <see cref="PartsAt"/> the next, when it has another block there; its tip. <see cref="Searched"/> when the parting was
        /// found to the block. <see cref="Unsure"/> when it disagreed and then stopped answering before the parting was found: it
        /// holds the chain only as far as the search had got, and nothing past that is confirmed on its account.
        /// </summary>
        private readonly record struct Held(long Height, long? PartsAt, long SourceTip, bool Searched = false, bool Unsure = false);

        /// <summary>
        /// How far <paramref name="source"/>'s main chain holds this node's best chain: the highest height at or below
        /// <paramref name="upTo"/> where both have the same block; the next height, when it has another block there; and its
        /// tip. Null when it did not answer. The checkpoint's headers are compiled in, so the two part above it if at all.
        /// </summary>
        private async Task<Held?> HeldByAsync(IBtcValidatingSource source, long upTo, CancellationToken ct)
        {
            var first = await source.MainChainAtAsync(upTo, ct);
            if (first == null) return null;
            var top = Math.Min(upTo, first.TipHeight);
            if (top <= _chain.CheckpointHeight) return new Held(top, null, first.TipHeight);
            var atTop = top == upTo ? first : await source.MainChainAtAsync(top, ct);
            if (atTop?.HashAt == null) return null;
            if (atTop.HashAt == _chain.At(top)?.Hash) return new Held(top, null, first.TipHeight);
            long low = _chain.CheckpointHeight, high = top;
            while (high - low > 1)
            {
                var mid = low + (high - low) / 2;
                BtcMainChainAnswer? answer;
                try { answer = await source.MainChainAtAsync(mid, ct); }
                catch (OperationCanceledException) { answer = null; } // its time ran out mid-search
                if (answer?.HashAt == null) return new Held(low, null, first.TipHeight, Unsure: true);
                if (answer.HashAt == _chain.At(mid)?.Hash) low = mid; else high = mid;
            }
            // The answers came over several requests, and the node's chain may have moved between them. The block it parts at
            // is asked again, with its tip as it now stands: a node that now holds this node's block there holds nothing that
            // says otherwise, and one that still holds another is judged by its current tip.
            BtcMainChainAnswer? again;
            try { again = await source.MainChainAtAsync(high, ct); }
            catch (OperationCanceledException) { again = null; }
            if (again?.HashAt == null) return new Held(low, null, first.TipHeight, Unsure: true);
            if (again.HashAt == _chain.At(high)?.Hash) return new Held(high, null, again.TipHeight, Unsure: true);
            return new Held(low, high, again.TipHeight, Searched: true);
        }

        private void Drop(IBtcSource peer, string why, TimeSpan avoidFor)
        {
            lock (_peerLock) _peers.Remove(peer);
            _resume.TryRemove(peer.Name, out _);
            _avoidUntil[peer.Name.Split(' ')[0]] = DateTime.UtcNow + avoidFor;
            try { peer.Dispose(); } catch { }
            LastProblem = $"dropped Bitcoin peer {peer.Name}: {why}";
        }

        private async Task EnsurePeersAsync(CancellationToken ct)
        {
            if (LivePeers().Count >= TargetPeers) return;

            if (_candidates.Count == 0 || DateTime.UtcNow - _candidatesAt > TimeSpan.FromMinutes(30))
            {
                var found = await _discover(ct);
                var random = new Random();
                _candidates = found.GroupBy(e => e.ToString()).Select(g => g.First()).OrderBy(_ => random.Next()).ToList();
                _candidatesAt = DateTime.UtcNow;
            }

            var attempts = 0;
            while (LivePeers().Count < TargetPeers && _candidates.Count > 0 && attempts < 12 && !ct.IsCancellationRequested)
            {
                // A candidate from a network none of the connected peers is in, while there is one.
                HashSet<string> groups;
                lock (_peerLock) groups = new HashSet<string>(_peers.Select(p => NetworkGroup(p.Name)), StringComparer.Ordinal);
                var pick = _candidates.FindIndex(c => !groups.Contains(NetworkGroup(c.ToString())));
                if (pick < 0) pick = 0;
                var endpoint = _candidates[pick];
                _candidates.RemoveAt(pick);
                if (_avoidUntil.TryGetValue(endpoint.ToString(), out var until) && until > DateTime.UtcNow) continue;
                lock (_peerLock)
                    if (_peers.Any(p => p.Name.StartsWith(endpoint.ToString() + " ", StringComparison.Ordinal))) continue;
                attempts++;
                var peer = await Task.Run(() => _connect(_network, endpoint), ct);
                if (peer == null)
                {
                    _avoidUntil[endpoint.ToString()] = DateTime.UtcNow + TimeSpan.FromMinutes(20);
                    continue;
                }
                lock (_peerLock) _peers.Add(peer);
            }
        }

        private async Task SyncHeadersAsync(CancellationToken ct)
        {
            var sources = LivePeers();
            // No peer at all: an explorer keeps the header chain moving, a few headers at a time. And when the tip is
            // older than Bitcoin leaves it, the explorers are asked as well, now and then.
            if (sources.Count == 0) sources = _fallbacks.ToList();
            else if (DateTime.UtcNow - (LastHeaderAtUtc > _createdAt ? LastHeaderAtUtc : _createdAt) > StaleAfter && DateTime.UtcNow - _fallbacksAskedAt > TimeSpan.FromMinutes(10))
            {
                _fallbacksAskedAt = DateTime.UtcNow;
                sources.AddRange(_fallbacks);
            }
            // The other validators, a few each round: what they follow is checked like what a peer serves, and the
            // branch with the most work is followed wherever it came from.
            var fromValidators = new HashSet<IBtcSource>();
            if (DateTime.UtcNow - _validatorsAskedAt >= ValidatorRound)
            {
                _validatorsAskedAt = DateTime.UtcNow;
                try
                {
                    foreach (var validator in _validators().Where(v => !_avoidUntil.TryGetValue(v.Name, out var until) || until <= DateTime.UtcNow))
                    {
                        fromValidators.Add(validator);
                        sources.Add(validator);
                    }
                }
                catch { }
            }

            foreach (var source in sources)
            {
                // A heavier branch can need more headers than one answer holds (12 from an explorer, 200 from a
                // validator) before it outweighs what it would replace, and each answer alone is then a side branch.
                // Its headers are kept for the rest of this source's turn, the source is asked to go on from the last
                // of them, and the branch so far is offered again with what comes next. Never more than
                // MaxPendingBranchHeaders.
                //
                // A turn goes on only while each answer moves it forward: the best chain grows, the branch kept grows,
                // or an answer of headers already held ends higher on the best chain than the last such answer (the
                // source started further back than where its branch leaves this one, and is asked on from there). And
                // no request starts once the turn has run HeaderTurn. A turn cut short that way, or by the round limit,
                // while still moving on is resumed on the source's next turn (see MaxResumedBranchHeaders).
                List<BtcHeader>? pending = null;
                string? askOnFrom = null;
                long heldUpTo = -1;
                if (_resume.TryRemove(source.Name, out var resumed) && StillResumable(resumed))
                {
                    pending = resumed.Branch;
                    askOnFrom = resumed.AskOnFrom;
                    heldUpTo = resumed.HeldUpTo;
                }
                var moved = false;
                var ranOut = false;
                var rounds = 0;
                var turn = System.Diagnostics.Stopwatch.StartNew();
                for (; rounds < 60 && !ct.IsCancellationRequested; rounds++)
                {
                    if (turn.Elapsed >= HeaderTurn)
                    {
                        ranOut = true;
                        break;
                    }
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeout.CancelAfter(TimeSpan.FromSeconds(30));
                    var locator = _chain.Locator();
                    if (pending != null) locator.Insert(0, pending[^1].Hash);
                    else if (askOnFrom != null) locator.Insert(0, askOnFrom);
                    var headers = await source.GetHeadersAsync(locator, timeout.Token);
                    if (headers == null)
                    {
                        if (IsPeer(source))
                        {
                            // A peer that broke the protocol is avoided as one serving headers that are not Bitcoin.
                            if (source.Offence is { } offence) Drop(source, offence, TimeSpan.FromHours(6));
                            else Drop(source, "no answer to a header request", TimeSpan.FromMinutes(10));
                        }
                        // A validator that does not answer, or answers with more than an answer holds, is not asked
                        // again for ten minutes (it may only be restarting).
                        else if (fromValidators.Contains(source)) _avoidUntil[source.Name] = DateTime.UtcNow + TimeSpan.FromMinutes(10);
                        break;
                    }
                    if (headers.Count == 0) break;
                    var hadPending = pending != null;
                    var extendsPending = pending != null && headers[0].PrevHash == pending[^1].Hash;
                    var run = extendsPending ? pending!.Concat(headers).ToList() : headers;
                    pending = null;
                    askOnFrom = null;

                    BtcHeaderAdd outcome;
                    string? reason;
                    lock (_viewLock) outcome = _chain.Add(run, out reason);
                    if (outcome == BtcHeaderAdd.SideBranch)
                    {
                        // An answer that does not go on from the branch kept adds nothing to it: the turn ends.
                        if (hadPending && !extendsPending) break;
                        // Nor is a header timed too far ahead followed yet, or anything after it (BtcHeaderChain.Add):
                        // asking on past it adds nothing that is checked.
                        var notAfter = BtcHeaderChain.Now() + BtcHeaderChain.MaxFutureSeconds;
                        if (run.Any(h => h.Time > notAfter)) break;
                        if (run.Count > MaxPendingBranchHeaders) break;
                        pending = run;
                        continue;
                    }
                    if (outcome == BtcHeaderAdd.Nothing && !hadPending)
                    {
                        // Every header already held, the last below the tip and above where the last such answer
                        // ended: the source may have a branch that leaves this one further on.
                        var lastHeld = _chain.HeightOf(headers[^1].Hash);
                        if (lastHeld is long at && at > heldUpTo && at < _chain.TipHeight)
                        {
                            heldUpTo = at;
                            askOnFrom = headers[^1].Hash;
                            continue;
                        }
                        break;
                    }
                    if (outcome == BtcHeaderAdd.Extended || outcome == BtcHeaderAdd.Reorganised)
                    {
                        moved = true;
                        LastHeaderAtUtc = DateTime.UtcNow;
                        if (outcome == BtcHeaderAdd.Reorganised)
                            LogUtility.Log($"Bitcoin view: {reason} (now at {_chain.TipHeight} {_chain.Tip.Hash}).", "BtcLightClient.SyncHeadersAsync()");
                    }
                    else if (outcome == BtcHeaderAdd.Refused)
                    {
                        // A branch through a block a validating node refused: a Bitcoin node lets go of a peer that serves
                        // one. A validator may only follow it for want of a validating node of its own: it is not avoided.
                        if (IsPeer(source)) Drop(source, reason ?? outcome.ToString(), TimeSpan.FromHours(1));
                        break;
                    }
                    else if (outcome == BtcHeaderAdd.Invalid || outcome == BtcHeaderAdd.Unconnected)
                    {
                        // Headers that are not Bitcoin, or another chain altogether: this peer is of no use. A
                        // validator that serves such is not asked again for an hour.
                        if (IsPeer(source)) Drop(source, reason ?? outcome.ToString(), TimeSpan.FromHours(6));
                        else if (fromValidators.Contains(source)) _avoidUntil[source.Name] = DateTime.UtcNow + TimeSpan.FromHours(1);
                        break;
                    }
                    if (outcome != BtcHeaderAdd.Extended || headers.Count < 2000) break;
                }

                // A turn that ran its whole time and never moved the best chain held the pass for nothing: the source
                // is left alone for a while, so that it cannot do so pass after pass.
                var leftAlone = false;
                if (ranOut && !moved)
                {
                    if (IsPeer(source)) { Drop(source, "held its header turn without the best chain moving", TimeSpan.FromHours(1)); leftAlone = true; }
                    else if (fromValidators.Contains(source)) { _avoidUntil[source.Name] = DateTime.UtcNow + TimeSpan.FromMinutes(10); leftAlone = true; }
                }
                // Cut short by its time or the round limit (not ended by the source), and not left alone: resumed on the
                // source's next turn.
                var cutShort = ranOut || rounds >= 60;
                if (cutShort && !leftAlone && !ct.IsCancellationRequested && (pending != null || askOnFrom != null)
                    && (pending == null || pending.Count <= MaxResumedBranchHeaders))
                    KeepResumePoint(source.Name, new ResumePoint(pending, pending == null ? askOnFrom : null, heldUpTo, DateTime.UtcNow));
            }
        }

        /// <summary>
        /// Whether where a turn was cut short still leads anywhere: not too old; a branch still connects to the best
        /// chain where it did and has not become it (its first headers may be held, its last is not); a held header to
        /// ask on from is still on the best chain, below its tip.
        /// </summary>
        private bool StillResumable(ResumePoint point)
        {
            if (DateTime.UtcNow - point.At > TimeSpan.FromMinutes(ResumeMinutes)) return false;
            if (point.Branch is { Count: > 0 } branch)
                return _chain.HeightOf(branch[0].PrevHash) != null && _chain.HeightOf(branch[^1].Hash) == null;
            return point.AskOnFrom != null && _chain.HeightOf(point.AskOnFrom) is long at && at < _chain.TipHeight;
        }

        /// <summary>Keeps a resume point, making room by letting the oldest go once <see cref="MaxResumedSources"/> are kept.</summary>
        private void KeepResumePoint(string sourceName, ResumePoint point)
        {
            _resume[sourceName] = point;
            while (_resume.Count > MaxResumedSources)
            {
                var oldest = _resume.OrderBy(p => p.Value.At).First().Key;
                _resume.TryRemove(oldest, out _);
            }
        }

        private async Task FetchWantedAsync(CancellationToken ct)
        {
            foreach (var height in _wanted.Keys.OrderBy(h => h).ToList())
            {
                if (ct.IsCancellationRequested) return;
                var header = _chain.At(height);
                if (header == null || File.Exists(PathOf(height, header.Hash)))
                {
                    _wanted.TryRemove(height, out _);
                    continue;
                }

                Block? block = null;
                foreach (var source in LivePeers().Concat(_fallbacks))
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeout.CancelAfter(TimeSpan.FromSeconds(60));
                    var candidate = await source.GetBlockAsync(header.Hash, timeout.Token);
                    if (candidate == null)
                    {
                        // A peer that answers headers but never delivers blocks held the report loop a minute a block, a
                        // peer at a time, and was never replaced (fifth review, round 22): two misses running drop it.
                        if (IsPeer(source) && _blockMisses.AddOrUpdate(source, 1, (_, n) => n + 1) >= 2)
                        {
                            _blockMisses.TryRemove(source, out _);
                            Drop(source, $"delivered no block twice running (last {height})", TimeSpan.FromHours(1));
                        }
                        continue;
                    }
                    _blockMisses.TryRemove(source, out _);
                    var problem = BtcBlockCheck.Verify(candidate, header, _network);
                    if (problem != null)
                    {
                        if (IsPeer(source)) Drop(source, $"served a wrong block for {height}: {problem}", TimeSpan.FromHours(6));
                        continue;
                    }
                    block = candidate;
                    break;
                }
                if (block == null)
                {
                    LastProblem = $"no source delivered Bitcoin block {height} {header.Hash}";
                    continue; // stays wanted; tried again on the next pass
                }

                try
                {
                    var path = PathOf(height, header.Hash);
                    var temp = path + ".tmp";
                    await File.WriteAllBytesAsync(temp, block.ToBytes(), ct);
                    File.Move(temp, path, overwrite: true);
                }
                catch (Exception ex) { LastProblem = $"could not store Bitcoin block {height}: {ex.Message}"; }
                Remember(header.Hash, block);
                _wanted.TryRemove(height, out _);
            }
        }

        /// <summary>Removes block files below the kept range, and files of blocks that are no longer on the best chain.</summary>
        private void Prune()
        {
            try
            {
                var floor = _chain.TipHeight - KeepBlocks;
                foreach (var file in Directory.EnumerateFiles(_blockDir, "*.blk"))
                {
                    var name = Path.GetFileNameWithoutExtension(file);
                    var split = name.IndexOf('_');
                    if (split <= 0 || !long.TryParse(name.Substring(0, split), out var height)) continue;
                    var onChain = _chain.At(height)?.Hash == name.Substring(split + 1);
                    if (height < floor || !onChain)
                        try { File.Delete(file); } catch { }
                }
            }
            catch { }
        }

        public void Dispose()
        {
            lock (_peerLock)
            {
                foreach (var peer in _peers) try { peer.Dispose(); } catch { }
                _peers.Clear();
            }
        }

        // ── The running instance ────────────────────────────────────────────────────────────────────────────

        /// <summary>The client of this node, once started. Null on a node that does not sign reports.</summary>
        public static BtcLightClient? Current { get; private set; }

        /// <summary>
        /// Creates the client for this node from the configured checkpoint, and brings its header chain up to the
        /// headers the chain has already attested (they are in state, already checked). Null with the reason when the
        /// checkpoint is not set.
        /// </summary>
        public static BtcLightClient? Create(out string? reason)
        {
            var checkpoint = BtcCheckpoint.Configured(out reason);
            if (checkpoint == null) return null;
            var network = FrostDkgAttestation.ConsensusNetwork;
            var chain = new BtcHeaderChain(checkpoint, BtcChainRules.Current);

            try
            {
                var meta = BtcAttestStore.GetMeta();
                if (meta != null && meta.CheckpointHeight == checkpoint.Height)
                {
                    var batch = new List<BtcHeader>(2000);
                    for (var h = checkpoint.Height + 1; h <= meta.TipHeight; h++)
                    {
                        var header = BtcAttestStore.HeaderAt(h);
                        if (header == null) break;
                        batch.Add(header);
                        if (batch.Count == 2000) { chain.Add(batch, out _); batch.Clear(); }
                    }
                    if (batch.Count > 0) chain.Add(batch, out _);
                }
            }
            catch { }

            var dir = Path.Combine(GetPathUtility.GetDatabasePath(), "BtcBlocks");
            Current = new BtcLightClient(network, chain, dir);
            if (Current.OwnNodeState == BtcOwnNodeState.None)
                Console.WriteLine($"[Bitcoin] {BtcOwnNode.Warning(BtcOwnNodeState.None, null, (Globals.LastBlock?.Height ?? 0) + 1)}");
            return Current;
        }
    }
}
