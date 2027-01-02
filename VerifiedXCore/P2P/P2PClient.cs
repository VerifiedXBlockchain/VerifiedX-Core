using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using NBitcoin.RPC;
using Newtonsoft.Json;
using VerifiedXCore.Beacon;
using VerifiedXCore.Data;
using VerifiedXCore.EllipticCurve;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Models.DST;
using VerifiedXCore.Nodes;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Numerics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace VerifiedXCore.P2P
{
    public class P2PClient : IAsyncDisposable, IDisposable
    {
        #region HubConnection Variables        
        /// <summary>
        /// Below are reserved for adjudicators to open up communications fortis pool participation and block solving.
        /// </summary>

        private static HubConnection? hubBeaconConnection; //reserved for beacon

        private static long _MaxHeight = -1;
        public static bool IsBeaconConnected => hubBeaconConnection?.State == HubConnectionState.Connected;

        #endregion

        #region Wallet Version Validation Helper

        /// <summary>
        /// Safely extracts the first 3 characters from wallet version string with proper validation
        /// HAL-12 Fix: Prevents ArgumentOutOfRangeException from malformed wallet version strings
        /// </summary>
        /// <param name="walletVersion">The wallet version string to process</param>
        /// <returns>A safe 3-character version prefix or default fallback</returns>
        private static string GetSafeWalletVersionPrefix(string? walletVersion)
        {
            try
            {
                if (string.IsNullOrEmpty(walletVersion))
                {
                    ErrorLogUtility.LogError("Received null or empty wallet version from peer", "GetSafeWalletVersionPrefix");
                    return "2.1"; // Default fallback version
                }

                // Validate minimum length requirement
                if (walletVersion.Length < 3)
                {
                    ErrorLogUtility.LogError($"Received short wallet version from peer: '{walletVersion}' (length: {walletVersion.Length})", "GetSafeWalletVersionPrefix");
                    // Pad short versions with zeros to meet 3-character requirement
                    return walletVersion.PadRight(3, '0');
                }

                // Validate that the first 3 characters are reasonable (basic format check)
                var versionPrefix = walletVersion.Substring(0, 3);
                if (System.Text.RegularExpressions.Regex.IsMatch(versionPrefix, @"^[0-9]+\.?[0-9]*$"))
                {
                    return versionPrefix;
                }
                else
                {
                    ErrorLogUtility.LogError($"Received malformed wallet version from peer: '{walletVersion}' - prefix: '{versionPrefix}'", "GetSafeWalletVersionPrefix");
                    return "2.1"; // Default fallback for invalid format
                }
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Unexpected error processing wallet version '{walletVersion}': {ex.Message}", "GetSafeWalletVersionPrefix");
                return "2.1"; // Safe fallback on any error
            }
        }

        #endregion

        #region Get Available HubConnections for Peers
        public static async Task RemoveNode(NodeInfo node)
        {
            if (Globals.AdjudicateAccount == null && Globals.Nodes.TryRemove(node.NodeIP, out _))
            {
                RetireReport(node.NodeIP); // a peer that is gone no longer confirms this node's address
                if (node.Connection != null)
                    await node.Connection.DisposeAsync();
            }
        }

        #endregion

        #region Check which HubConnections are actively connected

        public static async Task<bool> ArePeersConnected()
        {
            await DropDisconnectedPeers();
            return Globals.Nodes.Any();
        }
        public static async Task DropDisconnectedPeers()
        {
            foreach (var node in Globals.Nodes.Values)
            {
                if(!node.IsConnected)                
                    await RemoveNode(node);
            }
        }
        public static bool IsPrivateIP(string ip)
        {
            try
            {
                var ipParts = ip.Split('.').Select(int.Parse).ToArray();
                if (ipParts.Length != 4) return true; // Not a valid IPv4, treat as private
                if (ipParts[0] == 10)
                    return true; // 10.0.0.0/8
                if (ipParts[0] == 172 && ipParts[1] >= 16 && ipParts[1] <= 31)
                    return true; // 172.16.0.0/12
                if (ipParts[0] == 192 && ipParts[1] == 168)
                    return true; // 192.168.0.0/16
                if (ip == "127.0.0.1")
                    return true; // localhost loopback
                return false;
            }
            catch { return true; } // If parsing fails, treat as private
        }

        /// <summary>
        /// Auto-promotes the best non-private IP from ReportedIPs to Globals.ReportedIP
        /// when no IP was manually configured. Requires at least 2 peer confirmations.
        /// </summary>
        // NEW-20: reporters per reported address (a peer counts once), and a bound on how many addresses are tracked.
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, System.Collections.Concurrent.ConcurrentDictionary<string, byte>> _ipReporters = new();
        private const int MaxTrackedReportedIPs = 256;
        // A peer sees one address for this node, so it holds one vote: a new report moves it. Every dial selector skips
        // ReportedIPs, so without this one peer could fill the table with addresses this node would then never dial.
        private static readonly Dictionary<string, string> _reporterVote = new();
        private const int MaxTrackedReporters = 1024;
        private static readonly object _reportedIpLock = new();
        // Program.cs and Config.cs seed a manually configured address with this weight; peer votes never remove it.
        private const int ManualReportWeight = 99999;

        internal static void ResetReportedIPTracking()
        {
            lock (_reportedIpLock)
            {
                _ipReporters.Clear();
                _reporterVote.Clear();
            }
        }

        /// <summary>
        /// NEW-20: records a peer's report of this node's public address. The value was any string (up to ~1.15 MB), was
        /// counted per MESSAGE, and was never pruned: one peer sending ("IP", "6.6.6.6") twice fixed Globals.ReportedIP,
        /// which goes into the vBTC validator registration/heartbeat (FROST and caster traffic then routed to the peer),
        /// and distinct strings grew memory without bound. Only a valid IP address is accepted, it counts each reporting
        /// peer once, and at most 256 addresses are tracked.
        /// </summary>
        public static void RecordReportedIP(string? reported, string? reporter)
        {
            if (string.IsNullOrWhiteSpace(reported) || reported.Length > 45 || !System.Net.IPAddress.TryParse(reported.Trim(), out var parsed))
                return;
            var ip = VerifiedXCore.Utilities.RemoteIp.Text(parsed)!;
            // One endpoint, one vote: the reporter's address is canonicalised so other spellings of it are the same key.
            var who = !string.IsNullOrEmpty(reporter) && System.Net.IPAddress.TryParse(reporter.Trim(), out var reporterIp)
                ? VerifiedXCore.Utilities.RemoteIp.Text(reporterIp)!
                : string.IsNullOrEmpty(reporter) ? "?" : reporter;
            lock (_reportedIpLock)
            {
                _reporterVote.TryGetValue(who, out var previous);
                if (previous == ip)
                    return;
                if (previous == null && _reporterVote.Count >= MaxTrackedReporters)
                    return;
                if (_ipReporters.TryGetValue(ip, out var existingSet) ? existingSet.Count >= 64 : _ipReporters.Count >= MaxTrackedReportedIPs)
                    return;
                if (previous != null)
                    WithdrawReport(previous, who);

                var set = _ipReporters.GetOrAdd(ip, _ => new System.Collections.Concurrent.ConcurrentDictionary<string, byte>());
                set.TryAdd(who, 0);
                _reporterVote[who] = ip;
                Globals.ReportedIPs.AddOrUpdate(ip, set.Count, (_, existing) => Math.Max(existing, set.Count));
                TryAutoUpdateReportedIP(); // under the lock: a choice made from an older count cannot be published over a newer one
            }
        }

        /// <summary>Withdraws a peer's report of this node's address (the peer disconnected) and re-evaluates the address.</summary>
        public static void RetireReport(string? reporter)
        {
            if (string.IsNullOrEmpty(reporter))
                return;
            var who = System.Net.IPAddress.TryParse(reporter.Trim(), out var reporterIp) ? VerifiedXCore.Utilities.RemoteIp.Text(reporterIp)! : reporter;
            lock (_reportedIpLock)
            {
                if (!_reporterVote.TryGetValue(who, out var previous))
                    return;
                WithdrawReport(previous, who);
                TryAutoUpdateReportedIP();
            }
        }

        private static void WithdrawReport(string ip, string reporter)
        {
            _reporterVote.Remove(reporter);
            if (!_ipReporters.TryGetValue(ip, out var set))
                return;
            set.TryRemove(reporter, out _);
            var remaining = set.Count;
            if (remaining == 0)
                _ipReporters.TryRemove(ip, out _);
            if (Globals.ReportedIPs.TryGetValue(ip, out var current) && current >= ManualReportWeight)
                return;
            if (remaining == 0)
                Globals.ReportedIPs.TryRemove(ip, out _);
            else
                Globals.ReportedIPs[ip] = remaining;
        }

        /// <summary>
        /// The addresses an outbound dial skips as this node's own: only the confirmed <see cref="Globals.ReportedIP"/>.
        /// ReportedIPs holds every candidate peers have reported, so skipping all of them let peers keep this node from
        /// dialing addresses of their choosing.
        /// </summary>
        public static IEnumerable<string> OwnAddressesToSkip() =>
            string.IsNullOrWhiteSpace(Globals.ReportedIP) ? Array.Empty<string>() : new[] { Globals.ReportedIP };

        /// <summary>
        /// Sets <see cref="Globals.ReportedIP"/> from peers' reports unless it was configured. Re-evaluated on every report:
        /// a candidate with more confirming peers replaces the current address (a tie keeps it), and an address whose
        /// confirmations fall below two is dropped, so the first two peers to agree cannot fix it for the process lifetime.
        /// </summary>
        public static void TryAutoUpdateReportedIP()
        {
            lock (_reportedIpLock)
                AutoUpdateReportedIP();
        }

        private static void AutoUpdateReportedIP()
        {
            if (Globals.ReportedIPManuallySet)
                return;

            var current = Globals.ReportedIP;
            var currentVotes = !string.IsNullOrEmpty(current) && Globals.ReportedIPs.TryGetValue(current, out var votes) ? votes : 0;

            // The top non-private IP with at least 2 confirmations
            var best = Globals.ReportedIPs
                .Where(kv => !IsPrivateIP(kv.Key) && kv.Value >= 2)
                .OrderByDescending(kv => kv.Value)
                .FirstOrDefault();

            if (best.Key == null)
            {
                if (!string.IsNullOrEmpty(current) && currentVotes < 2)
                {
                    Globals.ReportedIP = "";
                    LogUtility.Log($"Auto-discovered IP address {current} lost its confirmations; cleared.", "P2PClient.TryAutoUpdateReportedIP()");
                }
                return;
            }

            if (best.Key == current || (currentVotes >= 2 && best.Value <= currentVotes))
                return;

            Globals.ReportedIP = best.Key;
            LogUtility.Log($"Auto-discovered IP address: {best.Key}", "P2PClient.TryAutoUpdateReportedIP()");
        }

        /// <summary>Peer confirmations a validator's own address needs before its registration and heartbeat carry it.</summary>
        public const int ValidatorIpConfirmations = 3;

        private static int _validatorIpHintLogged;

        /// <summary>
        /// The address a validator registers and heartbeats with: the configured one (<c>ipaddress=</c>), else the
        /// auto-discovered <see cref="Globals.ReportedIP"/> only while at least <see cref="ValidatorIpConfirmations"/> peers
        /// confirm it, else null. Two peers the node happens to dial are enough to set ReportedIP for its other uses; they
        /// are not enough to publish it on chain as the address FROST and caster traffic is sent to.
        /// </summary>
        public static string? ValidatorReportedIP()
        {
            var ip = Globals.ReportedIP;
            if (string.IsNullOrEmpty(ip))
                return null;
            if (Globals.ReportedIPManuallySet)
                return ip;
            if (Globals.ReportedIPs.TryGetValue(ip, out var votes) && votes >= ValidatorIpConfirmations)
                return ip;
            if (System.Threading.Interlocked.Exchange(ref _validatorIpHintLogged, 1) == 0)
                LogUtility.Log($"This validator's address {ip} has {votes} peer confirmation(s); it registers and heartbeats once {ValidatorIpConfirmations} peers confirm it. To run with fewer peers, set it with ipaddress=.",
                    "P2PClient.ValidatorReportedIP()");
            return null;
        }

        public static string MostLikelyIP()
        {
            return Globals.ReportedIPs.Count != 0 ?
                Globals.ReportedIPs
                    .Where(y => !IsPrivateIP(y.Key)) // Filter out private IPs
                    .OrderByDescending(y => y.Value)
                    .Select(y => y.Key)
                    .FirstOrDefault() ?? "NA" : "NA";
        }

        public static async Task DropLowBandwidthPeers()
        {
            if (Globals.AdjudicateAccount != null)
                return;

            await DropDisconnectedPeers();

            var PeersWithSamples = Globals.Nodes.Where(x => x.Value.SendingBlockTime > 60000)
                .Select(x => new
                {
                    Node = x.Value,
                    BandWidth = x.Value.TotalDataSent / ((double)x.Value.SendingBlockTime)
                })
                .OrderBy(x => x.BandWidth)
                .ToArray();

            var Length = PeersWithSamples.Length;
            if (Length < 3)
                return;

            var MedianBandWidth = Length % 2 == 0 ? .5 * (PeersWithSamples[Length / 2 - 1].BandWidth + PeersWithSamples[Length / 2].BandWidth) :
                PeersWithSamples[Length / 2 - 1].BandWidth;

            foreach (var peer in PeersWithSamples.Where(x => x.BandWidth < .5 * MedianBandWidth))
                await RemoveNode(peer.Node);                        
        }

        public static void UpdateMaxHeight(long height)
        {
            _MaxHeight = height;
        }

        public static long MaxHeight()
        {
            return Math.Max(Globals.LastBlock.Height, _MaxHeight);
        }

        /// <summary>
        /// The height the network has reached as <paramref name="reported"/> (each peer's own answer) says: the highest
        /// that at least two peers report, or the one peer's when only one reports; -1 when none does. A height only one
        /// of several peers claims is not taken as the network's, so one peer cannot make the others look behind.
        /// </summary>
        public static long NetworkHeight(IEnumerable<long> reported)
        {
            var highest = reported.Where(h => h >= 0).OrderByDescending(h => h).Take(2).ToList();
            return highest.Count == 0 ? -1 : highest[highest.Count - 1];
        }

        /// <summary>
        /// Whether this node may be behind the network: most of the peers that gave a height are more than <paramref name="by"/> blocks above
        /// <paramref name="tip"/>, or none gave one. Most of them, not the highest: a few must not be able to make this node look behind. So those
        /// that were dropped because a few claimed more count as well, and one this node is connected to as a peer and as a validator counts once.
        /// </summary>
        internal static bool MayBeBehind(long tip, int by)
        {
            var given = Services.PeerConnectionBackoff.DroppedHeights();
            // A connection that has not answered yet stands at 0, one that did not answer at -1.
            foreach (var peer in Globals.Nodes.Values.Concat(Globals.ValidatorNodes.Values).Where(n => n.NodeHeight > 0).GroupBy(n => Services.PeerConnectionBackoff.Normalize(n.NodeIP)))
                given[peer.Key] = peer.Max(n => n.NodeHeight);
            return given.Values.Count(h => h > tip + by) * 2 >= given.Count;
        }

        /// <summary>
        /// The height below which a peer is dropped for being behind: three blocks under the network's. While the network may be on two
        /// branches because the electors ended a committee's term (TermEnd), only a peer that gave no height is: the branch that
        /// goes on without them is the higher one, and dropping the others would leave this node with that branch alone.
        /// </summary>
        internal static long BehindBelow(IEnumerable<long> reported) =>
            Services.TermEnd.BranchesMayDiffer ? 0 : Math.Max(Globals.LastBlock.Height, NetworkHeight(reported)) - 3;

        #endregion

        #region Hub Dispose
        public void Dispose()
        {
            Dispose(disposing: true);
            GC.SuppressFinalize(this);
        }

        public async ValueTask DisposeAsync()
        {
            await DisposeAsyncCore().ConfigureAwait(false);

            Dispose(disposing: false);
            #pragma warning disable CA1816
            GC.SuppressFinalize(this);
            #pragma warning restore CA1816
        }

        protected virtual void Dispose(bool disposing)
        {
            // All disposal logic has been moved to DisposeAsyncCore to avoid sync-over-async deadlocks.
            // For proper resource cleanup, always prefer DisposeAsync() over Dispose().
        }

        protected virtual async ValueTask DisposeAsyncCore()
        {
            const int timeoutSeconds = 30;
            using var disposalCts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
            var disposalTasks = new List<Task>();

            foreach (var node in Globals.Nodes.Values)
            {
                if (node.Connection != null)
                {
                    disposalTasks.Add(DisposeNodeConnectionSafely(node, disposalCts.Token));
                }
            }

            if (disposalTasks.Count > 0)
            {
                try
                {
                    await Task.WhenAll(disposalTasks).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // Log timeout but continue - graceful degradation
                    LogUtility.Log($"Node disposal timed out after {timeoutSeconds} seconds, some connections may not be properly closed", "P2PClient.DisposeAsyncCore");
                }
                catch (Exception ex)
                {
                    // Log general errors but don't throw to ensure disposal completes
                    ErrorLogUtility.LogError($"Error during node disposal: {ex}", "P2PClient.DisposeAsyncCore");
                }
            }
        }

        private static async Task DisposeNodeConnectionSafely(NodeInfo node, CancellationToken cancellationToken)
        {
            try
            {
                await node.Connection.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // Log but don't throw - continue disposing other nodes
                ErrorLogUtility.LogError($"Error disposing connection for node {node.NodeIP}: {ex.Message}", "P2PClient.DisposeNodeConnectionSafely");
            }
        }

        #endregion

        #region Hubconnection Connect Methods 1-6

        private static ConcurrentDictionary<string, bool> ConnectLock = new ConcurrentDictionary<string, bool>();
        private static async Task Connect(Peers peer)
        {
            // FIX: Early MaxPeers check to prevent over-connection from parallel fire-and-forget calls.
            // Without this, multiple parallel Connect() calls launched by ParallelLoop can all pass
            // the initial Diff check in ConnectToPeers but complete after the limit is already reached.
            if (Globals.Nodes.Count >= Globals.MaxPeers)
                return;

            var url = "http://" + peer.PeerIP + ":" + Globals.Port + "/blockchain";
            // Only the attempt that took the lock gives it back. It was taken inside the try, so an attempt that lost the race
            // freed the lock of one still connecting in its finally, and the next pass of the connect loop started yet another
            // connection to the same peer.
            if (!ConnectLock.TryAdd(url, true))
                return;
            HubConnection? hubConnection = null;
            try
            {
                hubConnection = new HubConnectionBuilder().WithBoundedReplies()
                       .WithUrl(url, options =>
                       {
                           options.Transports = HubTransports.Allowed;
                           options.StayAtItsHost();
                       })                       
                       .Build();

                var IPAddress = GetPathUtility.IPFromURL(url);
                hubConnection.On<string, string>("GetMessage", async (message, data) =>
                {                    
                    if (message == "blk" || message == "IP")
                    {
                        if (data?.Length > 1179648)
                            return;

                        if (message != "IP")
                        {
                            // HAL-072 Fix: Pass cancellation token to prevent runaway deserialization
                            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                            await NodeDataProcessor.ProcessData(message, data, IPAddress, cts.Token);
                        }
                        else
                        {
                            RecordReportedIP(data?.ToString(), IPAddress);
                        }
                    }                    
                });

                await hubConnection.StartAsync(new CancellationTokenSource(8000).Token);
                if (hubConnection.ConnectionId == null)
                {
                    Globals.SkipPeers.TryAdd(peer.PeerIP, 0);
                    peer.FailCount += 1;
                    if (peer.FailCount > 4)
                        peer.IsOutgoing = false;
                    Peers.GetAll()?.UpdateSafe(peer);
                    await NodeInfo.DisposeQuietly(hubConnection); // started but never connected: nothing else holds it
                    return;
                }
                    

                var node = new NodeInfo
                {
                    Connection = hubConnection,
                    NodeIP = IPAddress,
                    NodeHeight = 0,
                    NodeLastChecked = null,
                    NodeLatency = 0,
                    IsSendingBlock = 0,
                    SendingBlockTime = 0,
                    TotalDataSent = 0
                };
                (node.NodeHeight, node.NodeLastChecked, node.NodeLatency) = await GetNodeHeight(hubConnection);

                node.IsValidator = await GetValidatorStatus(node.Connection);
                var walletVersion = await GetWalletVersion(node.Connection);

                if (walletVersion != null)
                {
                    // HAL-12 Fix: Use safe wallet version processing to prevent ArgumentOutOfRangeException
                    var safeVersion = GetSafeWalletVersionPrefix(walletVersion);
                    peer.WalletVersion = safeVersion;
                    node.WalletVersion = safeVersion;

                    // FIX: Re-check MaxPeers before adding — another parallel Connect() may have
                    // filled the remaining slots since our initial check at method entry.
                    if (Globals.Nodes.Count >= Globals.MaxPeers)
                    {
                        await hubConnection.DisposeAsync();
                        return;
                    }

                    Globals.Nodes.TryAdd(IPAddress, node);

                    if (Globals.Nodes.TryGetValue(IPAddress, out var currentNode))
                    {
                        _ = currentNode.ReplaceConnection(hubConnection);
                        currentNode.NodeIP = IPAddress;
                        currentNode.NodeHeight = node.NodeHeight;
                        currentNode.NodeLastChecked = node.NodeLastChecked;
                        currentNode.NodeLatency = node.NodeLatency;
                    }

                    ConsoleWriterService.OutputSameLine($"Connected to {Globals.Nodes.Count}/{Globals.MaxPeers}");
                    peer.IsOutgoing = true;
                    peer.FailCount = 0; //peer responded. Reset fail count
                    Peers.GetAll()?.UpdateSafe(peer);
                }
                else
                {
                    peer.WalletVersion = "2.1";
                    Peers.GetAll()?.UpdateSafe(peer);
                    //not on latest version. Disconnecting
                    await node.Connection.DisposeAsync();
                }                                
            }
            catch
            {
                Globals.SkipPeers.TryAdd(peer.PeerIP, 0);
                peer.FailCount += 1;
                if (peer.FailCount > 4)
                    peer.IsOutgoing = false;
                Peers.GetAll()?.UpdateSafe(peer);

                // LEAK-FIX: a failed StartAsync left the HubConnection (and its HttpClient / sockets)
                // undisposed on every failed dial.
                if (hubConnection != null)
                {
                    try { await hubConnection.DisposeAsync(); } catch { }
                }
            }
            finally
            {
                ConnectLock.TryRemove(url, out _);
            }
        }

        #endregion

        #region Connect to Peers
        public static async Task<bool> ConnectToPeers()
        {
            await NodeConnector.StartNodeConnecting();
            var peerDB = Peers.GetAll();

            await DropDisconnectedPeers();            

            // CHURN-FIX: peers evicted for lagging (or under connect-failure backoff) are excluded in
            // BOTH passes below, so a node dropped by the height check is not re-dialed 10s later.
            var cooldownIPs = PeerConnectionBackoff.BlockedIPs();

            var SkipIPs = new HashSet<string>(Globals.Nodes.Values.Select(x => x.NodeIP.Replace(":" + Globals.Port, ""))
                .Union(Globals.BannedIPs.Keys)
                .Union(OwnAddressesToSkip())
                .Union(Globals.SkipPeers.Keys)
                .Union(cooldownIPs));

            Random rnd = new Random();
            var newPeers = peerDB.Find(x => x.IsOutgoing == true).ToArray()
                .Where(x => !SkipIPs.Contains(x.PeerIP))
                .ToArray()
                .OrderBy(x => rnd.Next())
                .Concat(peerDB.Find(x => x.IsOutgoing == false).ToArray()
                .Where(x => !SkipIPs.Contains(x.PeerIP))
                .ToArray()
                .OrderBy(x => rnd.Next()))
                .ToArray();

            if(!newPeers.Any())
            {
                SkipIPs = new HashSet<string>(Globals.Nodes.Values.Select(x => x.NodeIP.Replace(":" + Globals.Port, ""))
                .Union(Globals.BannedIPs.Keys)
                .Union(cooldownIPs));

                newPeers = peerDB.Find(x => x.IsOutgoing == true).ToArray()
                .Where(x => !SkipIPs.Contains(x.PeerIP))
                .ToArray()
                .OrderBy(x => rnd.Next())
                .Concat(peerDB.Find(x => x.IsOutgoing == false).ToArray()
                .Where(x => !SkipIPs.Contains(x.PeerIP))
                .ToArray()
                .OrderBy(x => rnd.Next()))
                .ToArray();
            }

            var Diff = Globals.MaxPeers - Globals.Nodes.Count;
            newPeers.Take(Diff).ToArray().ParallelLoop(peer =>
            {
                _ = Connect(peer);
            });

            return Globals.MaxPeers != 0;         
        }

        public static async Task ManualConnectToPeers(Peers peer)
        {
            _ = Connect(peer);
        }

        public static async Task<bool> ConnectToPeersThroughFortis()
        {
            var fortisList = Globals.FortisPoolCache != "" ? JsonConvert.DeserializeObject<List<string>>(Globals.FortisPoolCache) : new List<string>();
            if(fortisList?.Count() > 0)
            {
                var peerDB = Peers.GetAll();

                await DropDisconnectedPeers();

                var fortisOnlyIPs = new HashSet<string>(fortisList.Select(x => x))
                    .Union(Globals.BannedIPs.Keys)
                    .Union(OwnAddressesToSkip());

                Random rnd = new Random();
                var newPeers = peerDB.Find(x => x.IsOutgoing == true).ToArray()
                    .Where(x => fortisOnlyIPs.Contains(x.PeerIP))
                    .ToArray()
                    .OrderBy(x => rnd.Next())
                    .Concat(peerDB.Find(x => x.IsOutgoing == false).ToArray()
                    .Where(x => fortisOnlyIPs.Contains(x.PeerIP))
                    .ToArray()
                    .OrderBy(x => rnd.Next()))
                    .ToArray();

                var Diff = Globals.MaxPeers - Globals.Nodes.Count;
                newPeers.Take(Diff).ToArray().ParallelLoop(peer =>
                {
                    _ = Connect(peer);
                });
            }

            return Globals.MaxPeers != 0;
        }
        public static async Task<bool> PingBackPeer(string peerIP)
        {
            try
            {
                var url = "http://" + peerIP + ":" + Globals.Port + "/blockchain";
                // Runs inside the asking peer's hub call: bounded, and the connection closed, or the call held its slot
                // for as long as the peer did not answer and the connection stayed open after it.
                await using var connection = new HubConnectionBuilder().WithBoundedReplies().WithUrl(url, options =>
                {
                    options.Transports = HubTransports.Allowed;
                    options.StayAtItsHost();
                }).Build();
                string response = "";
                using var cts = new CancellationTokenSource(ConnectCallTimeout);
                await connection.StartAsync(cts.Token);
                response = await connection.InvokeAsync<string>("PingBackPeer", cts.Token);

                if (response == "HelloBackPeer")
                {
                    return true;
                }
            }
            catch (Exception ex)
            {
                //peer did not response correctly or at all
                return false;
            }

            return false;
        }



        #endregion

        #region Send TX To Adjudicators
        public static async Task SendTXToAdjudicator(Transaction tx)
        {
            if (Globals.AdjudicateAccount != null)
                return;

            var SuccessNodes = new HashSet<string>();
            int failCount = 0;
            int tryCount = 0;
            while (SuccessNodes.Count < 1 && failCount < 3 && tryCount < 5)
            {
                foreach (var node in Globals.AdjNodes.Values.Where(x => !SuccessNodes.Contains(x.Address) && x.IsConnected == true))
                {
                    try
                    {                        
                        if (await node.InvokeAsync<bool>("ReceiveTX", new object?[] { tx }, 
                            () => new CancellationTokenSource(3000).Token))
                            SuccessNodes.Add(node.Address);

                        tryCount += 1;
                    }
                    catch (Exception ex)
                    {
                        failCount += 1;
                    }
                }

                failCount += 1;
            }

            ConsoleWriterService.Output($"Adj Success Count: {SuccessNodes.Count()}");
        }

        #endregion

        #region Get Block Span

        // A busy source gives the same empty answer as an older node missing
        // this height. Ask it once more within the call's original deadline.
        internal static async Task<T> AskBlock<T>(HubConnection connection, string method, object?[] args, CancellationToken cancel,
            Func<bool>? onEmpty = null)
        {
            for (int attempt = 0; ; attempt++)
            {
                var answer = await connection.InvokeCoreAsync<T>(method, args, cancel);
                if (answer != null && answer is not "" and not "0") return answer;
                if (onEmpty?.Invoke() == false || attempt != 0) return answer;
                await Task.Delay(125, cancel);
            }
        }

        public static async Task<long?> GetBlockSpan(long startHeight, long blockSpanBuffer, NodeInfo node)
        {
            try
            {
                using var source = new CancellationTokenSource(10000);
                var blockSpan = await AskBlock<long?>(node.Connection, "SendBlockSpan", new object?[] { startHeight, blockSpanBuffer }, source.Token);

                if (blockSpan == null)
                    return null;

                return blockSpan;
            }
            catch 
            { 

            }
            return null;
        }

        #endregion

        #region Get Block V2

        /// <summary>
        /// VX-20: most a peer's compressed reply (block span, active-validator list) may expand to. Spans are capped at
        /// 1 MB of blocks by the sender (BlockDownloadService.MaxBlockRequestBuffer); 8 MB leaves room for growth.
        /// </summary>
        // VX-20 (follow-up): replies are compressed from UTF-16 text (2 bytes per char). The server caps a list at
        // BlockServeLimits.MaxListBytes of JSON text, so an honest reply can decompress to twice that; an 8 MB bound
        // rejected (and banned) an honest peer serving a large span. Still a hard bound against expansion bombs.
        // VX-20 (follow-up 2): the server always returns at least one block, so a single block larger than MaxListBytes
        // (blocks may reach MaxBlockSizeBytes) is sent whole; the bound covers a full list plus one maximum-size block.
        public static int MaxRemoteDecompressedBytes =>
            (int)(2 * (BlockServeLimits.MaxListBytes + (Globals.MaxBlockSizeBytes > 0 ? Globals.MaxBlockSizeBytes : 10_485_760))) + 1024 * 1024; // unset -> config default (10 MB), as BlockStaging

        /// <summary>
        /// VX-20: decodes a SendBlockList reply; throws InvalidDataException when it expands past the bound, or when its
        /// text holds more objects and lists than blocks of its length can, before any of them is built.
        /// </summary>
        public static List<Block>? DecodeBlockSpan(string blockSpan)
        {
            var text = blockSpan.ToDecompress(MaxRemoteDecompressedBytes);
            if (PeerReplyLimits.BlockTextRefusal(text) is { } refusal)
                throw new InvalidDataException($"{BlockListRefused}{refusal}.");
            return JsonConvert.DeserializeObject<List<Block>>(text, JsonSecurityHelper.PeerObjectSettings);
        }

        private const string BlockListRefused = "A block list is refused: ";

        /// <summary>Why the peer that sent a block list <see cref="DecodeBlockSpan"/> refused is banned, as the ban records it.</summary>
        internal static string BlockSpanBanReason(InvalidDataException refused) =>
            refused.Message.StartsWith(BlockListRefused, StringComparison.Ordinal) ? "Block list text is not that of a list of blocks" : "Oversized compressed block span";

        public static async Task<List<Block>?> GetBlockList((long, long) heightSpan, NodeInfo node) //base example
        {
            var startTime = DateTime.Now;
            long blockSize = 0;

            try
            {
                using var source = new CancellationTokenSource(10000);
                var blockSpan = await AskBlock<string>(node.Connection, "SendBlockList", new object?[] { heightSpan.Item1, heightSpan.Item2 }, source.Token);
                if (string.IsNullOrEmpty(blockSpan) || blockSpan == "0") return null;
                // VX-20: bounded (it decompressed without limit, so a small reply could allocate gigabytes).
                var blockSpanList = DecodeBlockSpan(blockSpan);
                if (blockSpanList?.Count > 0) return blockSpanList;
            }
            catch (InvalidDataException ex)
            {
                // VX-20: a reply that expands past the bound, or whose text is not that of blocks, is a peer offence, not a transient error.
                ErrorLogUtility.LogError($"Block span from {node?.NodeIP} rejected: {ex.Message}", "P2PClient.GetBlockList()");
                if (!string.IsNullOrEmpty(node?.NodeIP))
                    BanService.BanPeer(node.NodeIP, BlockSpanBanReason(ex), "P2PClient.GetBlockList()");
            }
            catch (OutOfMemoryException)
            {
                throw; // VX-20: never swallowed
            }
            catch (Exception ex)
            {
                // VX-20: this catch was empty, so failures (including allocation failures) vanished.
                ErrorLogUtility.LogError($"Block span from {node?.NodeIP} failed: {ex.Message}", "P2PClient.GetBlockList()");
            }
            finally
            {
                Interlocked.Exchange(ref node.IsSendingBlock, 0);
                if (node != null)
                {
                    node.TotalDataSent += blockSize;
                    node.SendingBlockTime += (DateTime.Now - startTime).Milliseconds;
                }
            }

            await P2PClient.RemoveNode(node);

            return null;
        }

        #endregion

        #region Get Block
        /// <summary>How long a peer has to answer a request for one block. Test seam.</summary>
        internal static int BlockRequestTimeoutMs = 10_000;

        public static async Task<Block> GetBlock(long height, NodeInfo node) //base example
        {
            //if (Interlocked.Exchange(ref node.IsSendingBlock, 1) != 0)
            //    return null;

            var startTime = DateTime.Now;
            long blockSize = 0;
            Block Block = null;
            var empty = false;
            try
            {
                using var source = new CancellationTokenSource(BlockRequestTimeoutMs);
                // Count each empty answer, including a retry, only for heights the peer reports.
                Block = await AskBlock<Block>(node.Connection, "SendBlock", new object?[] { height - 1 }, source.Token, () =>
                {
                    if (height > node.NodeHeight || Interlocked.Increment(ref node.EmptyBlockAnswers) < 3) return true;
                    node.SlowAnswerUntil = TimeUtil.GetTime() + BlockDownloadService.NO_PROGRESS_EXIT_SECONDS;
                    return false;
                });
                if (Block == null) empty = true;
                else
                {
                    Interlocked.Exchange(ref node.EmptyBlockAnswers, 0);
                    blockSize = Block.Size;
                    if (Block.Height == height) return Block;
                }
            }
            catch { }
            finally
            {
                Interlocked.Exchange(ref node.IsSendingBlock, 0);
                if (node != null)
                {
                    node.TotalDataSent += blockSize;
                    node.SendingBlockTime += (DateTime.Now - startTime).Milliseconds;
                    // An answer that took more than half the time allowed: the peer is passed over for a while (BlockDownloadService).
                    if (!empty && (DateTime.Now - startTime).TotalMilliseconds > BlockRequestTimeoutMs / 2)
                        node.SlowAnswerUntil = TimeUtil.GetTime() + BlockDownloadService.NO_PROGRESS_EXIT_SECONDS;
                }
            }

            // An unavailable reply leaves this peer eligible for another turn.
            if (!empty) await P2PClient.RemoveNode(node);

            return null;
        }

        #endregion

        #region Get Height of Nodes for Timed Events

        public static async Task<(long, DateTime, int)> GetNodeHeight(HubConnection conn)
        {
            try
            {
                var startTimer = DateTime.UtcNow;
                var source = new CancellationTokenSource(10000);
                long remoteNodeHeight = await conn.InvokeAsync<long>("SendBlockHeight", source.Token);
                var endTimer = DateTime.UtcNow;
                var totalMS = (endTimer - startTimer).Milliseconds;

                return (remoteNodeHeight, startTimer, totalMS); 
            }
            catch { }
            return (-1, DateTime.UtcNow, 0);
        }

        public static async Task UpdateMethodCodes()
        {
            if (Globals.AdjudicateAccount == null)
                return;
            var Address = Globals.AdjudicateAccount.Address;
            var Height = -1L;
            while (true)
            {
                if (Height != Globals.LastBlock.Height)
                {
                    Height = Globals.LastBlock.Height;

                    Globals.Nodes.Values.ToArray().ParallelLoop(node =>
                    {
                        if (node.Address != Address && !UpdateMethodCodeAddresses.ContainsKey(node.NodeIP))
                        {
                            UpdateMethodCodeAddresses[node.NodeIP] = true;
                            _ = UpdateMethodCode(node);
                        }
                    });
                }

                await Task.Delay(1000);
            }
        }

        private static ConcurrentDictionary<string, bool> UpdateMethodCodeAddresses = new ConcurrentDictionary<string, bool>();

        private static async Task UpdateMethodCode(NodeInfo node)
        {
            while (true)
            {                
                try
                {
                    if (!node.IsConnected)
                    {
                        await Task.Delay(20);
                        continue;
                    }
                    
                    var Now = TimeUtil.GetMillisecondTime();
                    var Diff = 1000 - (int)(Now - node.LastMethodCodeTime);
                    if (Diff > 0)
                    {
                        await Task.Delay(Diff);
                        continue;
                    }

                    var state = ConsensusServer.GetState();
                    var Response = await node.Connection.InvokeCoreAsync<string>("RequestMethodCode",
                        new object[] { Globals.LastBlock.Height, state.MethodCode, state.Status == ConsensusStatus.Finalized },
                        new CancellationTokenSource(10000).Token);                         

                    if (Response != null)
                    {
                        // HAL-10 Fix: Handle new signed response format or legacy format  
                        var responseParts = Response.Split('|');
                        
                        string consensusData;
                        bool isSignedResponse = responseParts.Length == 4; // consensusData|timestamp|nonce|signature
                        
                        if (isSignedResponse)
                        {
                            // New signed format: consensusData|timestamp|nonce|signature
                            consensusData = responseParts[0];
                            var timestamp = responseParts[1];
                            var nonce = responseParts[2];
                            var signature = responseParts[3];

                            // Verify signature for enhanced security
                            if (signature != "unsigned" && signature != "error")
                            {
                                var messageToVerify = $"{consensusData}|{timestamp}|{nonce}";
                                
                                // Verify signature using the node's address (if available)
                                bool signatureValid = false;
                                try
                                {
                                    if (!string.IsNullOrEmpty(node.Address))
                                    {
                                        signatureValid = SignatureService.VerifySignature(node.Address, messageToVerify, signature);
                                    }
                                    else
                                    {
                                        // If no node address available, accept response but log it
                                        signatureValid = true;
                                        ErrorLogUtility.LogError($"No node address available for signature verification from {node.NodeIP}", "UpdateMethodCode");
                                    }
                                }
                                catch (Exception ex)
                                {
                                    ErrorLogUtility.LogError($"Signature verification failed for {node.NodeIP}: {ex.Message}", "UpdateMethodCode");
                                    signatureValid = false;
                                }

                                if (!signatureValid)
                                {
                                    ErrorLogUtility.LogError($"Invalid signature in consensus response from {node.NodeIP}", "UpdateMethodCode");
                                    continue; // Skip this response
                                }
                            }

                            // Validate timestamp freshness (within reasonable window)
                            if (long.TryParse(timestamp, out var responseTimestamp))
                            {
                                var currentTime = TimeUtil.GetTime();
                                var timeDiff = Math.Abs(currentTime - responseTimestamp);
                                
                                if (timeDiff > 30) // 30 second window for consensus coordination
                                {
                                    ErrorLogUtility.LogError($"Consensus response timestamp too old from {node.NodeIP}. Diff: {timeDiff}s", "UpdateMethodCode");
                                    continue;
                                }
                            }
                        }
                        else
                        {
                            // Legacy format: height:methodCode:isFinalized
                            consensusData = Response;
                        }

                        // Parse consensus data (height:methodCode:isFinalized)
                        var remoteMethodCode = consensusData.Split(':');
                        
                        // Validate we have exactly 3 parts before accessing array
                        if (remoteMethodCode.Length != 3)
                        {
                            ErrorLogUtility.LogError($"Invalid consensus data format from {node.NodeIP}. Expected 3 parts, got {remoteMethodCode.Length}: {consensusData}", "UpdateMethodCode");
                            continue;
                        }

                        // Use safe parsing with bounds validation
                        if (!long.TryParse(remoteMethodCode[0], out var nodeHeight))
                        {
                            ErrorLogUtility.LogError($"Invalid height value from {node.NodeIP}: {remoteMethodCode[0]}", "UpdateMethodCode");
                            continue;
                        }

                        if (!int.TryParse(remoteMethodCode[1], out var methodCode))
                        {
                            ErrorLogUtility.LogError($"Invalid method code from {node.NodeIP}: {remoteMethodCode[1]}", "UpdateMethodCode");
                            continue;
                        }

                        // Validate reasonable bounds for height and method code
                        if (nodeHeight < 0 || nodeHeight > long.MaxValue - 1000000) // Reasonable upper bound
                        {
                            ErrorLogUtility.LogError($"Height value out of bounds from {node.NodeIP}: {nodeHeight}", "UpdateMethodCode");
                            continue;
                        }

                        if (methodCode < 0 || methodCode > 1000) // Reasonable method code range
                        {
                            ErrorLogUtility.LogError($"Method code out of bounds from {node.NodeIP}: {methodCode}", "UpdateMethodCode");
                            continue;
                        }

                        // Parse finalized flag (only "1" is true, everything else is false)
                        var isFinalized = remoteMethodCode[2] == "1";

                        if (Now > node.LastMethodCodeTime)
                        {
                            lock (ConsensusServer.UpdateNodeLock)
                            {
                                node.LastMethodCodeTime = Now;
                                node.NodeHeight = nodeHeight;
                                node.MethodCode = methodCode;
                                node.IsFinalized = isFinalized;
                            }

                            ConsensusServer.RemoveStaleCache(node);
                        }
                    }
                }
                catch (OperationCanceledException ex)
                { 
                    // Connection timeout - log with limited frequency to prevent log flooding
                    if (TimeUtil.GetMillisecondTime() - node.LastMethodCodeTime > 30000) // Log only every 30 seconds
                    {
                        ErrorLogUtility.LogError($"Connection timeout to {node.NodeIP} in UpdateMethodCode", "UpdateMethodCode");
                    }
                }
                catch (Exception ex)
                {
                    ErrorLogUtility.LogError($"Unexpected error updating method code for {node.NodeIP}: {ex.Message}", "UpdateMethodCode");
                }

                await Task.Delay(20);
            }
        }

        public static async Task UpdateNodeHeights()
        {
            if (Globals.AdjudicateAccount == null)            
            {
                foreach (var node in Globals.Nodes.Values)
                    (node.NodeHeight, node.NodeLastChecked, node.NodeLatency) = await GetNodeHeight(node.Connection);
            }
        }

        #endregion

        #region Get Current Height of Nodes
        public static async Task<(bool, long)> GetCurrentHeight()
        {
            bool newHeightFound = false;
            long height = -1;

            while (!await P2PClient.ArePeersConnected())
                await Task.Delay(20);

            var myHeight = Globals.LastBlock.Height;
            await UpdateNodeHeights();

            foreach (var node in Globals.Nodes.Values)
            {
                var remoteNodeHeight = node.NodeHeight;
                if (myHeight < remoteNodeHeight)
                {
                    newHeightFound = true;
                    if (remoteNodeHeight > height)
                    {
                        height = remoteNodeHeight > height ? remoteNodeHeight : height;
                    }
                }
            }

            return (newHeightFound, height);
        }

        #endregion

        #region Connect Beacon ConnectBeacon_New

        /// <summary>How long opening a connection to a beacon's hub may take; the attempt is then cancelled and the connection closed.</summary>
        internal static TimeSpan BeaconConnectTimeout = TimeSpan.FromSeconds(3);

        /// <summary>How long a beacon's hub may take to answer a call; the call is then given up.</summary>
        internal static TimeSpan BeaconCallTimeout = TimeSpan.FromSeconds(30);

        /// <summary>
        /// The most a connection to a beacon's hub takes from it over its whole life: bytes, and messages besides keep-alive
        /// pings. A beacon answers each call with a yes or a no and sends a line of status, so this is far more than one
        /// needs; a connection past it ends (<see cref="PeerReplyLimits.WithReplyBudget"/>).
        /// </summary>
        internal const long BeaconReplyBytes = 1024 * 1024;
        internal const int BeaconReplyMessages = 256;

        /// <summary>
        /// Keeps a beacon connection at the beacon's own host, never this machine. Settable only so tests can reach a
        /// beacon on this machine; production code never replaces it.
        /// </summary>
        internal static Action<Microsoft.AspNetCore.Http.Connections.Client.HttpConnectionOptions> BeaconHostRule =
            options => options.StayAtItsHost(refuseLocalOnly: true);

        /// <summary>
        /// The time each beacon may take of one pass of the asset timer, its hub calls and its file downloads together. Once
        /// used up, the beacon is not asked again until the next pass, so a beacon that answers slowly, each answer within the
        /// time limits, holds the downloads from other beacons no longer than this, the call or download under way when it
        /// ran out, and the opening of a connection.
        /// </summary>
        internal static TimeSpan BeaconPassBudget = TimeSpan.FromSeconds(60);

        /// <summary>
        /// The time one pass of the asset timer may take with all beacons together. Its three stages (requests, downloads,
        /// notices) each have a third of it, and a stage that ends early leaves the rest to the stages after it. Once a
        /// stage's time is used up no beacon is asked again in it, and the stage starts its next pass where this one stopped
        /// (<see cref="ClientCallService"/>), so the entries still due wait their turn, uncounted.
        /// </summary>
        internal static TimeSpan BeaconPassTotal = TimeSpan.FromMinutes(3);

        /// <summary>The most beacon addresses one download request tries, each once: an honest transfer names one or two.</summary>
        internal const int MaxBeaconsPerRequest = 3;

        /// <summary>What the beacons have used of the current pass, by address: the time taken, and whether one failed.</summary>
        private sealed class BeaconPassState
        {
            public readonly System.Diagnostics.Stopwatch Clock = System.Diagnostics.Stopwatch.StartNew();
            /// <summary>The stage of the pass running (1 requests, 2 downloads, 3 notices): it may run until stage thirds of the pass total.</summary>
            public int Stage = 3;
            /// <summary>How many calls of the pass were not made because their stage had less than <see cref="BeaconStageFloor"/> left.</summary>
            public int CutShort;
            /// <summary>How many calls of the pass were made.</summary>
            public int CallsMade;
            public readonly ConcurrentDictionary<string, long> SpentTicks = new(StringComparer.OrdinalIgnoreCase);
            public readonly ConcurrentDictionary<string, long> NoticeTicks = new(StringComparer.OrdinalIgnoreCase);
            public readonly ConcurrentDictionary<string, byte> Failed = new(StringComparer.OrdinalIgnoreCase);
        }

        /// <summary>
        /// The current pass of the asset timer: a beacon that failed to answer, or has used up <see cref="BeaconPassBudget"/>,
        /// is not asked again until the next pass. Null outside a pass.
        /// </summary>
        private static readonly AsyncLocal<BeaconPassState?> BeaconPass = new();

        /// <summary>Starts a pass of the asset timer for the calling flow, unless one is already running in it.</summary>
        internal static void BeginBeaconPass()
        {
            if (BeaconPass.Value == null)
                BeaconPass.Value = new BeaconPassState();
        }

        /// <summary>
        /// Whether the beacon at the address is not asked again in the current pass: it failed to answer, used up its time,
        /// or the pass used up its own (<see cref="BeaconPassTotal"/>).
        /// </summary>
        internal static bool BeaconFailedThisPass(string ipAddress) => BeaconPass.Value is { } pass
            && (pass.Failed.ContainsKey(BeaconKey(ipAddress)) || BeaconTimeLeft(pass, ipAddress) < BeaconOwnFloor || PassTimeLeft(pass) <= TimeSpan.Zero);

        /// <summary>
        /// The least of its own time in the pass a beacon must have left to be asked (<see cref="BeaconStageFloor"/>, at most a
        /// quarter of <see cref="BeaconPassBudget"/>): with less, a call to it would be cut before it had a fair time to answer,
        /// so it is skipped for the rest of the pass instead, uncounted and not marked failed.
        /// </summary>
        internal static TimeSpan BeaconOwnFloor => BeaconStageFloor < BeaconPassBudget / 4 ? BeaconStageFloor : BeaconPassBudget / 4;

        /// <summary>The same floor for a beacon's notice allowance (at most a quarter of <see cref="BeaconNoticeAllowance"/>).</summary>
        internal static TimeSpan BeaconNoticeFloor => BeaconStageFloor < BeaconNoticeAllowance / 4 ? BeaconStageFloor : BeaconNoticeAllowance / 4;

        /// <summary>Whether the current pass of the asset timer has used up its time (<see cref="BeaconPassTotal"/>).</summary>
        internal static bool BeaconPassOver => BeaconPass.Value is { } pass && PassTimeLeft(pass) <= TimeSpan.Zero;

        /// <summary>
        /// The least time a stage must have left for an entry to be started in it, or a call to a beacon made in it: one made
        /// with less would be cut to what is left before the beacon had a fair time to answer. A connection's opening and a
        /// call's limit, at most a twelfth of the pass (15 s of the default 3 min).
        /// </summary>
        internal static TimeSpan BeaconStageFloor =>
            BeaconConnectTimeout + BeaconCallTimeout < BeaconPassTotal / 12 ? BeaconConnectTimeout + BeaconCallTimeout : BeaconPassTotal / 12;

        /// <summary>Whether the current stage has less than <see cref="BeaconStageFloor"/> left, so no entry is started in it.</summary>
        internal static bool BeaconStageNearlyOver => BeaconPass.Value is { } pass && PassTimeLeft(pass) < BeaconStageFloor;

        /// <summary>How many calls of the current pass were not made because their stage had too little time left.</summary>
        internal static int BeaconCallsCutThisPass => BeaconPass.Value?.CutShort ?? 0;

        /// <summary>How many calls of the current pass were made (hub calls and file downloads).</summary>
        internal static int BeaconCallsMadeThisPass => BeaconPass.Value?.CallsMade ?? 0;

        /// <summary>Notes a call to a beacon made outside <see cref="InvokeBeacon"/> (a file download), if a pass is running.</summary>
        internal static void NoteBeaconCallMade()
        {
            if (BeaconPass.Value is { } pass)
                Interlocked.Increment(ref pass.CallsMade);
        }

        private static TimeSpan PassTimeLeft(BeaconPassState pass) => BeaconPassTotal * pass.Stage / 3 - pass.Clock.Elapsed;

        /// <summary>Starts a stage of the current pass (1 requests, 2 downloads, 3 notices), if one is running.</summary>
        internal static void BeginBeaconStage(int stage)
        {
            if (BeaconPass.Value is { } pass)
                pass.Stage = Math.Clamp(stage, 1, 3);
        }

        /// <summary>Notes that the beacon at the address failed to answer in the current pass, if one is running.</summary>
        internal static void NoteBeaconFailed(string ipAddress) => BeaconPass.Value?.Failed.TryAdd(BeaconKey(ipAddress), 0);

        /// <summary>Counts time the beacon at the address took against its time in the current pass, if one is running.</summary>
        internal static void ChargeBeacon(string ipAddress, TimeSpan taken) =>
            BeaconPass.Value?.SpentTicks.AddOrUpdate(BeaconKey(ipAddress), taken.Ticks, (_, spent) => spent + taken.Ticks);

        /// <summary>
        /// The time each beacon's notices that a download was taken may take of one pass, apart from
        /// <see cref="BeaconPassBudget"/>: a notice is sent after the download is saved as done, so it is not held back by the
        /// time the download itself took. Once used up, the beacon's other notices in the pass are not sent.
        /// </summary>
        internal static TimeSpan BeaconNoticeAllowance = TimeSpan.FromSeconds(30);

        /// <summary>Whether a notice to the beacon at the address is not sent in the current pass: it failed, or used up its notice allowance.</summary>
        internal static bool BeaconNoticeSkippedThisPass(string ipAddress) => BeaconPass.Value is { } pass
            && (pass.Failed.ContainsKey(BeaconKey(ipAddress)) || BeaconNoticeTimeLeft(pass, ipAddress) < BeaconNoticeFloor || PassTimeLeft(pass) <= TimeSpan.Zero);

        private static TimeSpan BeaconNoticeTimeLeft(BeaconPassState pass, string ipAddress) =>
            BeaconNoticeAllowance - TimeSpan.FromTicks(pass.NoticeTicks.TryGetValue(BeaconKey(ipAddress), out var spent) ? spent : 0);

        private static TimeSpan BeaconTimeLeft(BeaconPassState pass, string ipAddress) =>
            BeaconPassBudget - TimeSpan.FromTicks(pass.SpentTicks.TryGetValue(BeaconKey(ipAddress), out var spent) ? spent : 0);

        /// <summary>An address as one text however it is written (127.000.000.001 is 127.0.0.1).</summary>
        private static string BeaconKey(string ipAddress) => IPAddress.TryParse(ipAddress, out var address) ? address.ToString() : ipAddress;

        /// <summary>
        /// Whether a beacon's address is one this node connects to a beacon's hub at: an IPv4 address written in four parts,
        /// as the node's beacon addresses are. A name is not looked up for it.
        /// </summary>
        internal static bool IsBeaconAddress(string? host) =>
            host != null && host.Split('.').Length == 4 && IPAddress.TryParse(host, out var address)
            && address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork;

        /// <summary>The most a beacon's HTTP answer may hold before the socket opens: a negotiate answer is a few hundred bytes.</summary>
        internal const int BeaconAnswerBytes = 16 * 1024;

        /// <summary>The most a beacon connection holds unread from its socket (SignalR's TransportMaxBufferSize; its default is 1 MiB).</summary>
        internal const long BeaconTransportBufferBytes = 64 * 1024;

        /// <summary>
        /// The longest hub message a beacon connection takes. Half of <see cref="BeaconTransportBufferBytes"/>, so a longer
        /// one is refused as soon as it is seen, not left waiting for room in the transport until the call's time limit.
        /// </summary>
        internal const long BeaconMessageBytes = BeaconTransportBufferBytes / 2;

        /// <summary>
        /// Reads each HTTP answer of a beacon connection whole before handing it on, refusing one longer than
        /// <see cref="BeaconAnswerBytes"/> (announced or as read) and stopping the read when the connection's opening is
        /// cancelled, so neither a long answer nor a slow one is read on past the opening's time limit.
        /// </summary>
        internal sealed class BoundedBeaconAnswers : DelegatingHandler
        {
            private readonly CancellationToken _opening;
            public BoundedBeaconAnswers(HttpMessageHandler inner, CancellationToken opening) : base(inner) => _opening = opening;

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                using var both = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _opening);
                var response = await base.SendAsync(request, both.Token);
                try
                {
                    if (response.Content.Headers.ContentLength > BeaconAnswerBytes)
                        throw new HttpRequestException($"A beacon's answer is longer than {BeaconAnswerBytes} bytes.");
                    using var body = await response.Content.ReadAsStreamAsync(both.Token);
                    var buffer = new byte[BeaconAnswerBytes + 1];
                    var read = 0;
                    int n;
                    while ((n = await body.ReadAsync(buffer.AsMemory(read), both.Token)) > 0)
                    {
                        read += n;
                        if (read > BeaconAnswerBytes)
                            throw new HttpRequestException($"A beacon's answer is longer than {BeaconAnswerBytes} bytes.");
                    }
                    var content = new ByteArrayContent(buffer, 0, read);
                    foreach (var header in response.Content.Headers)
                        if (!string.Equals(header.Key, "Content-Length", StringComparison.OrdinalIgnoreCase))
                            content.Headers.TryAddWithoutValidation(header.Key, header.Value);
                    response.Content.Dispose();
                    response.Content = content;
                    return response;
                }
                catch
                {
                    response.Dispose();
                    throw;
                }
            }
        }

        /// <summary>
        /// The most a beacon connection's socket takes from the beacon over its life: the reply budget, and room for the
        /// handshake's answer and keep-alive pings.
        /// </summary>
        internal const long BeaconSocketBytes = BeaconReplyBytes + 64 * 1024;

        /// <summary>
        /// A beacon connection's socket, ended once it has taken more than its bound from the beacon. Everything else is the
        /// socket's own.
        /// </summary>
        internal sealed class BoundedBeaconSocket : System.Net.WebSockets.WebSocket
        {
            private readonly System.Net.WebSockets.WebSocket _socket;
            private readonly long _bound;
            private long _taken;
            public BoundedBeaconSocket(System.Net.WebSockets.WebSocket socket, long bound) { _socket = socket; _bound = bound; }

            private void Take(int count)
            {
                if ((_taken += count) <= _bound) return;
                _socket.Abort();
                throw new System.Net.WebSockets.WebSocketException(System.Net.WebSockets.WebSocketError.Faulted, $"A beacon sent more than {_bound} bytes on one connection.");
            }

            public override async Task<System.Net.WebSockets.WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
            {
                var result = await _socket.ReceiveAsync(buffer, cancellationToken);
                Take(result.Count);
                return result;
            }

            public override async ValueTask<System.Net.WebSockets.ValueWebSocketReceiveResult> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken)
            {
                var result = await _socket.ReceiveAsync(buffer, cancellationToken);
                Take(result.Count);
                return result;
            }

            public override System.Net.WebSockets.WebSocketCloseStatus? CloseStatus => _socket.CloseStatus;
            public override string? CloseStatusDescription => _socket.CloseStatusDescription;
            public override System.Net.WebSockets.WebSocketState State => _socket.State;
            public override string? SubProtocol => _socket.SubProtocol;
            public override void Abort() => _socket.Abort();
            public override Task CloseAsync(System.Net.WebSockets.WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) =>
                _socket.CloseAsync(closeStatus, statusDescription, cancellationToken);
            public override Task CloseOutputAsync(System.Net.WebSockets.WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) =>
                _socket.CloseOutputAsync(closeStatus, statusDescription, cancellationToken);
            public override void Dispose() => _socket.Dispose();
            public override Task SendAsync(ArraySegment<byte> buffer, System.Net.WebSockets.WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken) =>
                _socket.SendAsync(buffer, messageType, endOfMessage, cancellationToken);
            public override ValueTask SendAsync(ReadOnlyMemory<byte> buffer, System.Net.WebSockets.WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken) =>
                _socket.SendAsync(buffer, messageType, endOfMessage, cancellationToken);
            public override ValueTask SendAsync(ReadOnlyMemory<byte> buffer, System.Net.WebSockets.WebSocketMessageType messageType, System.Net.WebSockets.WebSocketMessageFlags messageFlags, CancellationToken cancellationToken) =>
                _socket.SendAsync(buffer, messageType, messageFlags, cancellationToken);
        }

        /// <summary>How long closing a beacon connection is waited for; the close goes on after it if the beacon is slow.</summary>
        internal static TimeSpan BeaconCloseWait = TimeSpan.FromSeconds(1);

        /// <summary>
        /// Closes a beacon connection, waiting for it at most <see cref="BeaconCloseWait"/>. One still opening is closed once
        /// its opening ends. Touches no store.
        /// </summary>
        private static async Task CloseBeaconConnection(HubConnection connection)
        {
            try { await connection.DisposeAsync().AsTask().WaitAsync(BeaconCloseWait); }
            catch { }
        }

        /// <summary>
        /// Opens a connection to a beacon's hub, or returns null. It does not reconnect once lost, takes no more than
        /// <see cref="BeaconReplyBytes"/> and <see cref="BeaconReplyMessages"/> from the beacon, and is closed when it
        /// does not open within <see cref="BeaconConnectTimeout"/>, whenever the beacon answers.
        /// </summary>
        internal static async Task<HubConnection?> OpenBeaconConnection(string url, string uplReq, string dwnlReq)
        {
            var beaconRef = Globals.BeaconReference.Reference;
            if (beaconRef == null || !Uri.TryCreate(url, UriKind.Absolute, out var uri) || !IsBeaconAddress(uri.Host))
                return null;

            // Not disposed with the method: the connection's HTTP answers are read under its token (BoundedBeaconAnswers).
            var cancel = new CancellationTokenSource(BeaconConnectTimeout);
            var opening = cancel.Token;
            var connection = new HubConnectionBuilder().WithBoundedReplies()
            .WithReplyBudget(BeaconReplyBytes, BeaconReplyMessages, BeaconMessageBytes)
            .WithUrl(url, options => {
                options.Headers.Add("beaconRef", beaconRef);
                options.Headers.Add("walver", Globals.CLIVersion);
                options.Headers.Add("uplReq", uplReq);
                options.Headers.Add("dwnlReq", dwnlReq);
                options.Transports = HubTransports.Allowed;
                // The beacon is named by whoever sent the NFT: no redirect, and never this machine (BeaconClient.NewBeaconHandler).
                BeaconHostRule(options);
                // What the beacon answers over HTTP before the socket opens (the negotiate request) is held to
                // BeaconAnswerBytes and stops being read when the opening is cancelled.
                // What waits unread from the socket, the handshake's answer included, before the hub protocol reads it.
                options.TransportMaxBufferSize = BeaconTransportBufferBytes;
                // Everything the socket takes from the beacon, counted as it arrives: the transport holds a message until its
                // end, so a message that does not end is cut here, before any parser sees it. With no socket of the host
                // rule's own to wrap, none is opened: a beacon socket is never left unbounded.
                options.WrapHostRule(inner => new BoundedBeaconAnswers(inner, opening), socket => new BoundedBeaconSocket(socket, BeaconSocketBytes));
            })
            .Build();

            LogUtility.Log("Connecting to Beacon", "ConnectBeacon()");

            connection.Closed += (sender) =>
            {
                LogUtility.Log("Closed to Beacon", "ConnectBeacon()");
                return Task.CompletedTask;
            };

            connection.On<string, string>("GetBeaconData", async (message, data) => {
                switch (message)
                {
                    case "status":
                        LogUtility.Log("Success! Connected to Beacon", "ConnectBeacon()");
                        break;
                    case "disconnect":
                        await DisconnectBeacon();
                        break;
                }
            });

            try
            {
                // Bounded twice: the attempt is cancelled at the time limit, and not waited for past it.
                await connection.StartAsync(opening).WaitAsync(BeaconConnectTimeout);
            }
            catch (Exception ex)
            {
                cancel.Cancel();
                // Closed once the attempt has ended, so a beacon that answers late leaves nothing open.
                await CloseBeaconConnection(connection);
                LogUtility.Log("Failed! Connecting to Beacon: Reason - " + ex.Message, "ConnectBeacon()");
                return null;
            }

            if (connection.State != HubConnectionState.Connected || string.IsNullOrEmpty(connection.ConnectionId))
            {
                await CloseBeaconConnection(connection);
                return null;
            }
            return connection;
        }

        public static async Task<bool> ConnectBeacon_New(string url, Beacons beacon, string uplReq = "n", string dwnlReq = "n")
        {
            try
            {
                var beaconHubConnection = await OpenBeaconConnection(url, uplReq, dwnlReq);
                if (beaconHubConnection == null)
                    return false;

                BeaconNodeInfo nBeacon = new BeaconNodeInfo
                {
                    Connection = beaconHubConnection,
                    Beacons = beacon,
                    IPAddress = beacon.IPAddress,
                    ConnectDate = DateTime.UtcNow,
                    LastCallDate = DateTime.UtcNow,
                    Downloading = false,
                    Uploading = false,
                };

                // A lost connection gives up its entry; the next call to the beacon opens a new one.
                beaconHubConnection.Closed += (sender) =>
                {
                    Globals.Beacon.TryRemove(new KeyValuePair<string, BeaconNodeInfo>(beacon.IPAddress, nBeacon));
                    return Task.CompletedTask;
                };

                // The connection this one replaces is closed.
                BeaconNodeInfo? replaced = null;
                Globals.Beacon.AddOrUpdate(beacon.IPAddress, nBeacon, (_, prior) => { replaced = prior; return nBeacon; });
                if (replaced?.Connection != null && !ReferenceEquals(replaced.Connection, beaconHubConnection))
                    await CloseBeaconConnection(replaced.Connection);

                if (beaconHubConnection.State != HubConnectionState.Connected)
                {
                    Globals.Beacon.TryRemove(new KeyValuePair<string, BeaconNodeInfo>(beacon.IPAddress, nBeacon));
                    return false;
                }

                return true;
            }
            catch (Exception ex)
            {
                ValidatorLogUtility.Log("Failed! Connecting to Adjudicator: Reason - " + ex.ToString(), "ConnectAdjudicator()");
                return false;
            }
        }

        /// <summary>
        /// Calls a beacon's hub and returns its answer, or null when it was not reached or did not answer within
        /// <see cref="BeaconCallTimeout"/>. A connection to the beacon that is already open (an upload's) is used and left
        /// open; otherwise one is opened for this call alone and closed after it. A beacon that is not reached or does not
        /// answer, or has used up its time in the current pass of the asset timer (<see cref="BeaconPassBudget"/>, or for a
        /// notice <see cref="BeaconNoticeAllowance"/>), is not asked again in that pass.
        /// </summary>
        internal static async Task<bool?> InvokeBeacon(string ipAddress, string method, object?[] args, bool notice = false)
        {
            // A notice is held to the beacon's notice allowance in the pass instead of its time in the pass; either is
            // skipped once the beacon failed in the pass.
            var pass = BeaconPass.Value;
            if (pass != null && pass.Failed.ContainsKey(BeaconKey(ipAddress)))
                return null;
            // Within a pass, a call is also given up when the beacon's time (or notice allowance) in the pass runs out.
            var limit = BeaconCallTimeout;
            if (pass != null)
            {
                // Not made with less than the floor left in its stage: it would be cut before the beacon had a fair time to
                // answer. Not the beacon's failure; the entry is not counted for it (BeaconCallsCutThisPass).
                // Likewise with less than the floor left of the beacon's own time in the pass (or of its notice allowance).
                if (PassTimeLeft(pass) < BeaconStageFloor
                    || (notice ? BeaconNoticeTimeLeft(pass, ipAddress) < BeaconNoticeFloor : BeaconTimeLeft(pass, ipAddress) < BeaconOwnFloor))
                {
                    Interlocked.Increment(ref pass.CutShort);
                    return null;
                }
                var left = notice ? BeaconNoticeTimeLeft(pass, ipAddress) : BeaconTimeLeft(pass, ipAddress);
                if (PassTimeLeft(pass) < left)
                    left = PassTimeLeft(pass);
                if (left <= TimeSpan.Zero)
                    return null;
                if (left < limit)
                    limit = left;
                Interlocked.Increment(ref pass.CallsMade);
            }
            var clock = System.Diagnostics.Stopwatch.StartNew();
            HubConnection? own = null;
            try
            {
                HubConnection? connection;
                if (Globals.Beacon.TryGetValue(ipAddress, out var held) && held.IsConnected)
                    connection = held.Connection;
                else
                {
                    own = await OpenBeaconConnection("http://" + ipAddress + ":" + Globals.Port + "/beacon", "n", "y");
                    if (own == null)
                    {
                        NoteBeaconFailed(ipAddress);
                        return null;
                    }
                    connection = own;
                }

                using var cancel = new CancellationTokenSource(limit);
                return await connection.InvokeCoreAsync<bool>(method, args, cancel.Token).WaitAsync(limit);
            }
            catch (Exception ex)
            {
                NoteBeaconFailed(ipAddress);
                SCLogUtility.Log($"Beacon {ipAddress} did not answer {method}: {ex.Message}", "P2PClient.InvokeBeacon()");
                return null;
            }
            finally
            {
                if (own != null)
                    await CloseBeaconConnection(own);
                if (!notice)
                    ChargeBeacon(ipAddress, clock.Elapsed);
                else
                    pass?.NoticeTicks.AddOrUpdate(BeaconKey(ipAddress), clock.Elapsed.Ticks, (_, spent) => spent + clock.Elapsed.Ticks);
            }
        }

        #endregion

        #region Connect Beacon
        public static async Task ConnectBeacon(string url, string uplReq = "n", string dwnlReq = "n")
        {
            try
            {
                var beaconRef = Globals.BeaconReference.Reference;
                if(beaconRef == null)
                {
                    throw new HubException("Cannot connect without a Beacon Reference");
                }

                hubBeaconConnection = new HubConnectionBuilder().WithBoundedReplies()
                .WithReplyBudget(BeaconReplyBytes, BeaconReplyMessages)
                .WithUrl(url, options => {
                    options.Headers.Add("beaconRef", beaconRef);
                    options.Headers.Add("walver", Globals.CLIVersion);
                    options.Headers.Add("uplReq", uplReq);
                    options.Headers.Add("dwnlReq", dwnlReq);
                    options.Transports = HubTransports.Allowed;
                    // The beacon is named by whoever sent the NFT: no redirect, and never this machine (BeaconClient.NewBeaconHandler).
                    options.StayAtItsHost(refuseLocalOnly: true);
                })
                .Build();

                LogUtility.Log("Connecting to Beacon", "ConnectBeacon()");

                var ipAddress = GetPathUtility.IPFromURL(url);
                hubBeaconConnection.Reconnecting += (sender) =>
                {
                    LogUtility.Log("Reconnecting to Beacon", "ConnectBeacon()");
                    Console.WriteLine("[" + DateTime.Now.ToString() + "] Connection to Beacon lost. Attempting to Reconnect.");
                    return Task.CompletedTask;
                };

                hubBeaconConnection.Reconnected += (sender) =>
                {
                    LogUtility.Log("Success! Reconnected to Beacon", "ConnectBeacon()");
                    Console.WriteLine("[" + DateTime.Now.ToString() + "] Connection to Beacon has been restored.");
                    return Task.CompletedTask;
                };

                hubBeaconConnection.Closed += (sender) =>
                {
                    LogUtility.Log("Closed to Beacon", "ConnectBeacon()");
                    Console.WriteLine("[" + DateTime.Now.ToString() + "] Connection to Beacon has been closed.");
                    return Task.CompletedTask;
                };

                //Globals.AdjudicatorConnectDate = DateTime.UtcNow;

                hubBeaconConnection.On<string, string>("GetBeaconData", async (message, data) => {
                    if (message == "send" ||
                    message == "receive" ||
                    message == "status" ||
                    message == "disconnect")
                    {
                        switch (message)
                        {
                            case "status":
                                Console.WriteLine(data);
                                LogUtility.Log("Success! Connected to Beacon", "ConnectBeacon()");
                                break;
                            case "send":
                                await BeaconProcessor.ProcessData(message, data);
                                break;
                            case "receive":
                                await BeaconProcessor.ProcessData(message, data);
                                break;
                            case "disconnect":
                                await DisconnectBeacon();
                                break;
                        }
                    }
                });

                await hubBeaconConnection.StartAsync();

            }
            catch (Exception ex)
            {
                ValidatorLogUtility.Log("Failed! Connecting to Adjudicator: Reason - " + ex.ToString(), "ConnectAdjudicator()");
            }
        }


        #endregion

        #region Disconnect Beacon
        public static async Task DisconnectBeacon()
        {
            try
            {
                if (hubBeaconConnection != null)
                {
                    if (IsBeaconConnected)
                    {
                        await hubBeaconConnection.DisposeAsync();
                        ConsoleWriterService.Output($"Success! Disconnected from Beacon on: {DateTime.Now}");
                    }
                }
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError("Failed! Did not disconnect from Beacon: Reason - " + ex.ToString(), "DisconnectBeacon()");
            }
        }


        #endregion

        #region File Upload To Beacon Beacon NEW

        public static async Task<bool> BeaconUploadRequest(BeaconNodeInfo beaconNode, List<string> assets, string scUID, string nextOwnerAddress, string md5List, string preSigned = "NA")
        {
            bool result = false;
            string signature = "";
            string locatorRetString = "";
            var scState = SmartContractStateTrei.GetSmartContractState(scUID);
            var beaconRef = await BeaconReference.GetReference();

            if (beaconRef == null)
            {
                return result;
            }

            if (scState == null)
            {
                return result; // SC does not exist
            }
            else
            {
                if (preSigned != "NA")
                {
                    signature = preSigned;
                }
                else
                {
                    var account = AccountData.GetSingleAccount(scState.OwnerAddress);
                    if (account != null)
                    {
                        BigInteger b1 = BigInteger.Parse(account.GetKey, NumberStyles.AllowHexSpecifier);//converts hex private key into big int.
                        PrivateKey privateKey = new PrivateKey("secp256k1", b1);

                        signature = SignatureService.CreateSignature(scUID, privateKey, account.PublicKey);
                    }
                    else
                    {
                        return result;
                    }
                }

            }

            //send file size, beacon will reply if it is ok to send.
            var bsd = new BeaconData.BeaconSendData
            {
                CurrentOwnerAddress = scState.OwnerAddress,
                Assets = assets,
                SmartContractUID = scUID,
                Signature = signature,
                NextAssetOwnerAddress = nextOwnerAddress,
                Reference = beaconRef,
                MD5List = md5List,
            };

            try
            {
                var beaconString = beaconNode.Beacons.BeaconLocator.ToStringFromBase64();
                var beacon = JsonConvert.DeserializeObject<BeaconInfo.BeaconInfoJson>(beaconString);
                if (beacon != null)
                {
                    var url = "http://" + beacon.IPAddress + ":" + Globals.Port + "/beacon";
                    if (!beaconNode.IsConnected)
                        await ConnectBeacon_New(url, beaconNode.Beacons, "y");
                }

                if (beaconNode.IsConnected)
                {
                    if (beaconNode.Connection != null)
                    {
                        using var cancel = new CancellationTokenSource(BeaconCallTimeout);
                        var response = await beaconNode.Connection.InvokeCoreAsync<bool>("ReceiveUploadRequest", new object?[] { bsd }, cancel.Token).WaitAsync(BeaconCallTimeout);
                        if (!response)
                        {
                            var errorMsg = string.Format("Failed to talk to beacon.");
                            ErrorLogUtility.LogError(errorMsg, "P2PClient.BeaconUploadRequest(List<BeaconInfo.BeaconInfoJson> locators, List<string> assets, string scUID) - try");
                        }

                        Globals.Beacon.TryGetValue(beaconNode.IPAddress, out var globalBeacon);
                        if(globalBeacon != null)
                        {
                            globalBeacon.Uploading= true;
                            globalBeacon.LastCallDate = DateTime.UtcNow;
                            Globals.Beacon[beaconNode.IPAddress] = globalBeacon;
                        }
                        result = true;
                    }
                }
                else
                {
                    //failed to connect. Cancel TX
                    if (beacon != null)
                    {
                        SCLogUtility.Log($"Failed to connect to beacon. Beacon Info: {beacon.Name} - {beacon.IPAddress}", "P2PClient.BeaconUploadRequest()");
                    }
                    else
                    {
                        SCLogUtility.Log($"Failed to connect to beacon. Beacon was null.", "P2PClient.BeaconUploadRequest()");
                    }

                    return result;
                }

            }
            catch (Exception ex)
            {
                var errorMsg = string.Format("Failed to send bsd to Beacon. Error Message : {0}", ex.ToString());
                ErrorLogUtility.LogError(errorMsg, "P2PClient.BeaconUploadRequest(List<BeaconInfo.BeaconInfoJson> locators, List<string> assets, string scUID) - catch");
            }


            return result;
        }

        #endregion

        #region File Download from Beacon - BeaconAccessRequest

        public static async Task<bool> BeaconDownloadRequest(List<string> locators, List<string> assets, string scUID, string preSigned = "NA")
        {
            var result = false;
            string signature = "";
            string locatorRetString = "";
            var beaconRef = await BeaconReference.GetReference();

            if (beaconRef == null)
            {
                return false;
            }

            var scState = SmartContractStateTrei.GetSmartContractState(scUID);
            if (scState == null)
            {
                return false; // SC does not exist
            }
            else
            {
                if(preSigned != "NA")
                {
                    signature = preSigned;
                }
                else
                {
                    var account = AccountData.GetSingleAccount(scState.OwnerAddress);
                    if (account == null && scState.NextOwner != null)
                        account = AccountData.GetSingleAccount(scState.NextOwner);

                    if (account != null)
                    {
                        BigInteger b1 = BigInteger.Parse(account.GetKey, NumberStyles.AllowHexSpecifier);//converts hex private key into big int.
                        PrivateKey privateKey = new PrivateKey("secp256k1", b1);

                        signature = SignatureService.CreateSignature(scUID, privateKey, account.PublicKey);
                    }
                    else
                    {
                        return false;
                    }
                }
            }

            var bdd = new BeaconData.BeaconDownloadData
            {
                Assets = assets,
                SmartContractUID = scUID,
                Signature = signature,
                Reference = beaconRef
            };

            // Every name is checked before the beacon is asked; the contract's folder is made by the download that saves
            // an asset in it, once the node's asset storage has room for it (BeaconClient.Receive_New).
            foreach (var asset in bdd.Assets)
            {
                if (!NFTAssetFileUtility.TryResolveAssetPath(asset, bdd.SmartContractUID, false, out _))
                    throw new ArgumentException($"Unsafe NFT asset path refused. File: '{asset}', Contract: '{bdd.SmartContractUID}'");
            }

            // At most MaxBeaconsPerRequest addresses are tried, each once; the other locators are left alone.
            var tried = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var locator in locators)
            {
                try
                {
                    var beaconString = locator.ToStringFromBase64();
                    var beacon = JsonConvert.DeserializeObject<BeaconInfo.BeaconInfoJson>(beaconString);
                    if (beacon != null && (tried.Contains(BeaconKey(beacon.IPAddress ?? "")) || tried.Count >= MaxBeaconsPerRequest))
                        continue;
                    if (beacon != null)
                        tried.Add(BeaconKey(beacon.IPAddress ?? ""));
                    if (beacon != null)
                    {
                        Globals.Beacons.TryGetValue(beacon.IPAddress, out var globalBeacon);
                        if (globalBeacon == null)
                        {
                            var beaconDb = Beacons.GetBeacons();
                            if (beaconDb != null)
                            {
                                var beaconCheck = beaconDb.Query().Where(x => x.IPAddress == beacon.IPAddress).FirstOrDefault();
                                if (beaconCheck == null)
                                {
                                    BeaconInfo.BeaconInfoJson beaconLoc1 = new BeaconInfo.BeaconInfoJson
                                    {
                                        IPAddress = beacon.IPAddress,
                                        Port = beacon.Port,
                                        Name = beacon.Name,
                                        BeaconUID = beacon.BeaconUID
                                    };

                                    var beaconLocJson1 = JsonConvert.SerializeObject(beaconLoc1);
                                    //Globals.Locators.TryAdd(beaconLoc1.BeaconUID, beaconLocJson1.ToBase64());
                                    Beacons beacon1 = new Beacons
                                    {
                                        IPAddress = beacon.IPAddress,
                                        Name = beacon.Name,
                                        Port = beacon.Port,
                                        BeaconUID = beacon.BeaconUID,
                                        AutoDeleteAfterDownload = true,
                                        FileCachePeriodDays = 2,
                                        IsPrivateBeacon = false,
                                        SelfBeacon = false,
                                        SelfBeaconActive = false,
                                        BeaconLocator = beaconLocJson1.ToBase64(),
                                        Learned = true,
                                    };

                                    beaconDb.InsertSafe(beacon1);

                                    Globals.Beacons.TryAdd(beacon1.IPAddress, beacon1);
                                }
                                else
                                {
                                    Globals.Beacons.TryAdd(beacon.IPAddress, beaconCheck);
                                }
                            }

                        }
                        var response = await InvokeBeacon(beacon.IPAddress, "ReceiveDownloadRequest", new object?[] { bdd });
                        if (response != true)
                        {
                            var errorMsg = string.Format("Failed to talk to beacon.");
                            ErrorLogUtility.LogError(errorMsg, "P2PClient.BeaconDownloadRequest() - try");
                        }
                        else
                        {
                            if (Globals.Beacon.TryGetValue(beacon.IPAddress, out var beaconNodeInfo))
                            {
                                beaconNodeInfo.Downloading = true;
                                beaconNodeInfo.LastCallDate = DateTime.UtcNow;
                            }
                            result = true;
                        }
                    }
                }
                catch(Exception ex)
                {
                    var errorMsg = string.Format("Failed to send bdd to Beacon. Error Message : {0}", ex.ToString());
                    Console.WriteLine(errorMsg);
                    ErrorLogUtility.LogError(errorMsg, "P2PClient.BeaconDownloadRequest() - catch");
                }
            }

            return result;
        }

        #endregion

        #region Beacon IsReady Flag send
        public static async Task BeaconFileIsReady(string scUID, string assetName, string locator)
        {
            try
            {
                string[] payload = { scUID, assetName };
                var payloadJson = JsonConvert.SerializeObject(payload);

                var beaconString = locator.ToStringFromBase64();
                var beacon = JsonConvert.DeserializeObject<BeaconInfo.BeaconInfoJson>(beaconString);
                if (beacon != null)
                {
                    Globals.Beacons.TryGetValue(beacon.IPAddress, out var globalBeacon);
                    if (globalBeacon == null)
                    {
                        var beaconDb = Beacons.GetBeacons();
                        if (beaconDb != null)
                        {
                            var beaconCheck = beaconDb.Query().Where(x => x.IPAddress == beacon.IPAddress).FirstOrDefault();
                            if (beaconCheck == null)
                            {
                                BeaconInfo.BeaconInfoJson beaconLoc1 = new BeaconInfo.BeaconInfoJson
                                {
                                    IPAddress = beacon.IPAddress,
                                    Port = beacon.Port,
                                    Name = beacon.Name,
                                    BeaconUID = beacon.BeaconUID
                                };

                                var beaconLocJson1 = JsonConvert.SerializeObject(beaconLoc1);
                                //Globals.Locators.TryAdd(beaconLoc1.BeaconUID, beaconLocJson1.ToBase64());
                                Beacons beacon1 = new Beacons
                                {
                                    IPAddress = beacon.IPAddress,
                                    Name = beacon.Name,
                                    Port = beacon.Port,
                                    BeaconUID = beacon.BeaconUID,
                                    AutoDeleteAfterDownload = true,
                                    FileCachePeriodDays = 2,
                                    IsPrivateBeacon = false,
                                    SelfBeacon = false,
                                    SelfBeaconActive = false,
                                    BeaconLocator = beaconLocJson1.ToBase64(),
                                    Learned = true,
                                };

                                beaconDb.InsertSafe(beacon1);

                                Globals.Beacons.TryAdd(beacon1.IPAddress, beacon1);
                            }
                            else
                            {
                                Globals.Beacons.TryAdd(beacon.IPAddress, beaconCheck);
                            }
                        }

                    }

                    var response = await InvokeBeacon(beacon.IPAddress, "BeaconDataIsReady", new object?[] { payloadJson });
                    if (response != true)
                    {
                        var errorMsg = string.Format("Failed to talk to beacon.");
                        SCLogUtility.Log(errorMsg, "P2PClient.BeaconFileIsReady() - try");
                    }
                }
            }
            catch(Exception ex)
            {
                ErrorLogUtility.LogError($"Unknown Error: {ex.ToString()}", "P2PClient.BeaconFileIsReady() - catch");
            }

        }

        #endregion

        #region Beacon Is File Ready
        public static async Task<bool> BeaconFileReadyCheck(string scUID, string assetName, string locator)
        {
            bool result = false;
            try
            {
                string[] payload = { scUID, assetName };
                var payloadJson = JsonConvert.SerializeObject(payload);

                var beaconString = locator.ToStringFromBase64();
                var beacon = JsonConvert.DeserializeObject<BeaconInfo.BeaconInfoJson>(beaconString);
                if (beacon != null)
                {
                    Globals.Beacons.TryGetValue(beacon.IPAddress, out var globalBeacon);
                    if (globalBeacon == null)
                    {
                        var beaconDb = Beacons.GetBeacons();
                        if (beaconDb != null)
                        {
                            var beaconCheck = beaconDb.Query().Where(x => x.IPAddress == beacon.IPAddress).FirstOrDefault();
                            if (beaconCheck == null)
                            {
                                BeaconInfo.BeaconInfoJson beaconLoc1 = new BeaconInfo.BeaconInfoJson
                                {
                                    IPAddress = beacon.IPAddress,
                                    Port = beacon.Port,
                                    Name = beacon.Name,
                                    BeaconUID = beacon.BeaconUID
                                };

                                var beaconLocJson1 = JsonConvert.SerializeObject(beaconLoc1);
                                //Globals.Locators.TryAdd(beaconLoc1.BeaconUID, beaconLocJson1.ToBase64());
                                Beacons beacon1 = new Beacons
                                {
                                    IPAddress = beacon.IPAddress,
                                    Name = beacon.Name,
                                    Port = beacon.Port,
                                    BeaconUID = beacon.BeaconUID,
                                    AutoDeleteAfterDownload = true,
                                    FileCachePeriodDays = 2,
                                    IsPrivateBeacon = false,
                                    SelfBeacon = false,
                                    SelfBeaconActive = false,
                                    BeaconLocator = beaconLocJson1.ToBase64(),
                                    Learned = true,
                                };

                                beaconDb.InsertSafe(beacon1);

                                Globals.Beacons.TryAdd(beacon1.IPAddress, beacon1);
                            }
                            else
                            {
                                Globals.Beacons.TryAdd(beacon.IPAddress, beaconCheck);
                            }
                        }

                    }

                    return await InvokeBeacon(beacon.IPAddress, "BeaconIsFileReady", new object?[] { payloadJson }) == true;
                }
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Unknown Error: {ex.ToString()}", "P2PClient.BeaconFileIsReady() - catch");
            }

            return result;

        }

        #endregion

        #region Beacon File Is Downloaded
        public static async Task<bool> BeaconFileIsDownloaded(string scUID, string assetName, string locator)
        {
            bool result = false;
            try
            {
                string[] payload = { scUID, assetName };
                var payloadJson = JsonConvert.SerializeObject(payload);

                var beaconString = locator.ToStringFromBase64();
                var beacon = JsonConvert.DeserializeObject<BeaconInfo.BeaconInfoJson>(beaconString);
                if (beacon != null)
                {
                    Globals.Beacons.TryGetValue(beacon.IPAddress, out var globalBeacon);
                    if (globalBeacon == null)
                    {
                        var beaconDb = Beacons.GetBeacons();
                        if (beaconDb != null)
                        {
                            var beaconCheck = beaconDb.Query().Where(x => x.IPAddress == beacon.IPAddress).FirstOrDefault();
                            if (beaconCheck == null)
                            {
                                BeaconInfo.BeaconInfoJson beaconLoc1 = new BeaconInfo.BeaconInfoJson
                                {
                                    IPAddress = beacon.IPAddress,
                                    Port = beacon.Port,
                                    Name = beacon.Name,
                                    BeaconUID = beacon.BeaconUID
                                };

                                var beaconLocJson1 = JsonConvert.SerializeObject(beaconLoc1);
                                //Globals.Locators.TryAdd(beaconLoc1.BeaconUID, beaconLocJson1.ToBase64());
                                Beacons beacon1 = new Beacons
                                {
                                    IPAddress = beacon.IPAddress,
                                    Name = beacon.Name,
                                    Port = beacon.Port,
                                    BeaconUID = beacon.BeaconUID,
                                    AutoDeleteAfterDownload = true,
                                    FileCachePeriodDays = 2,
                                    IsPrivateBeacon = false,
                                    SelfBeacon = false,
                                    SelfBeaconActive = false,
                                    BeaconLocator = beaconLocJson1.ToBase64(),
                                    Learned = true,
                                };

                                beaconDb.InsertSafe(beacon1);

                                Globals.Beacons.TryAdd(beacon1.IPAddress, beacon1);
                            }
                            else
                            {
                                Globals.Beacons.TryAdd(beacon.IPAddress, beaconCheck);
                            }
                        }

                    }

                    // Sent once, after the download is saved as done: held to the beacon's notice allowance in the pass, not
                    // to the time its downloads took.
                    // True when the beacon took the notice, whatever it answered.
                    return await InvokeBeacon(beacon.IPAddress, "BeaconFileIsDownloaded", new object?[] { payloadJson }, notice: true) != null;
                }
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Unknown Error: {ex.Message}", "P2PClient.BeaconFileIsDownloaded() - catch");
            }

            return result;

        }

        #endregion

        #region Get Lead Adjudicators
        public static async Task<Adjudicators?> GetLeadAdjudicator()
        {
            Adjudicators? LeadAdj = null;

            var peersConnected = await P2PClient.ArePeersConnected();

            if (!peersConnected)
            {
                //Need peers
                return null;
            }
            else
            {
                var myHeight = Globals.LastBlock.Height;

                foreach(var node in Globals.Nodes.Values)
                {
                    try
                    {
                        var leadAdjudictor = await node.InvokeAsync<Adjudicators>("SendLeadAdjudicator", Array.Empty<object>(),
                            () => new CancellationTokenSource(3000).Token, "SendLeadAdjudicator");                        

                        if (leadAdjudictor != null)
                        {
                            var adjudicators = Adjudicators.AdjudicatorData.GetAll();
                            if (adjudicators != null)
                            {
                                var lAdj = adjudicators.FindOne(x => x.IsLeadAdjuidcator == true);
                                if (lAdj == null)
                                {
                                    adjudicators.InsertSafe(leadAdjudictor);
                                    LeadAdj = leadAdjudictor;
                                }
                            }
                        }                        
                    }
                    catch (Exception ex)
                    {
                        //node is offline
                    }
                }
            }
            return LeadAdj;
        }

        #endregion

        #region Send Transactions to mempool 
        public static async Task SendTXMempool(Transaction txSend)
        {
            try
            {
                if (!string.IsNullOrEmpty(Globals.ValidatorAddress))
                {
                    await P2PValidatorClient.SendTXMempool(txSend);//send directly to vals
                }

                var txJson = JsonConvert.SerializeObject(txSend);
                _ = ClientCallService.Broadcast("7777", txSend, "SendTxToMempool");
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Error sending tx: {ex}", "P2PClient.SendTxMempool");
            }
        }

        /// <summary>
        /// What the peers asked answered a relayed transaction: took it, refused it, or gave no answer in time; and to how
        /// many peers connected in to this node it was pushed (they are not asked, do not answer, and whether it reached
        /// them is not known).
        /// </summary>
        /// <param name="NotAsked">Peers not asked before the deadline because the relay queue was full: the transaction is
        /// relayed to them when the queue frees (P2PClient.SendTXMempool), with no answer awaited.</param>
        public sealed record RelayAnswers(int Took, int Refused, int Unanswered, int PushedToInbound = 0, int NotAsked = 0)
        {
            public int Asked => Took + Refused + Unanswered;

            /// <summary>No peer took it, and every peer that answered refused it (some may not have answered). Not proof that no
            /// peer has it: a peer may refuse and still keep it, refuse one already in a block, or answer so unjudged when full.</summary>
            public bool EveryAnswerRefused => Took == 0 && Refused > 0;

            /// <summary>What the peers' answers come to, in one word: a peer took it; each of them refused it; this node is the
            /// only one that has it; or none is known to have it and not each has said no (one was silent, was not asked, or was
            /// only pushed it). <see cref="Unknown"/> is never read as a failure.</summary>
            public string Status => Took > 0 ? TakenByPeers
                : Asked + NotAsked + PushedToInbound == 0 ? HeldHere
                : Refused > 0 && Unanswered + NotAsked + PushedToInbound == 0 ? RefusedByAll
                : Unknown;
            public const string TakenByPeers = "TakenByPeers", HeldHere = "HeldHere", RefusedByAll = "Refused", Unknown = "Unknown";

            /// <summary>Why no peer is known to have the transaction, or null when one took it.</summary>
            public string? NoneTookReason()
            {
                if (Took > 0) return null;
                var also = new List<string>();
                if (NotAsked > 0) also.Add($"{NotAsked} peer(s) were not asked in time because the relay queue was full, and it is relayed to them when it frees");
                if (PushedToInbound > 0) also.Add($"it was pushed to {PushedToInbound} peer(s) connected in to this node, which do not answer (whether it reached them is not known)");
                var rest = also.Count > 0 ? "; " + string.Join("; ", also) : "";
                if (Asked == 0)
                    return NotAsked == 0 && PushedToInbound == 0 ? "no peer is connected, so it was sent to nobody" : $"no peer answered{rest}";
                return $"none of the {Asked} peers asked took it ({Refused} refused it, {Unanswered} did not answer in time){rest}";
            }
        }

        /// <summary>How long a relay that waits for its peers' answers waits for them, all told.</summary>
        public static TimeSpan RelayAnswerLimit = TimeSpan.FromSeconds(5);

        private static bool IsTake(string? answer) => answer is "ATMP" or "AIMP";

        /// <summary>
        /// Sends a transaction to the peers this node connects to and waits for their answers: "ATMP" or "AIMP" took it,
        /// "TFVP" refused it. It finishes as soon as one takes it, when every peer has answered, when this node begins to exit,
        /// or at <see cref="RelayAnswerLimit"/> from its start, whichever is first; the limit covers the relay slots too (the
        /// 100 ms slot every relay to the outbound peers takes, and for a validator one of the validator relay's HAL-16 slots).
        /// Each slot is waited for on its own, so a full queue of the one does not hold back the answers of the other. Peers
        /// connected in to this node are handed it as well, without waiting.
        /// For a send whose sender must know whether it went anywhere (TransactionData.RelayOwn).
        /// </summary>
        public static async Task<RelayAnswers> SendTXMempoolAndHear(Transaction txSend)
        {
            var deadline = new CancellationTokenSource(RelayAnswerLimit); // ends every ask; disposed once all have ended
            var toValidators = !string.IsNullOrEmpty(Globals.ValidatorAddress);
            static List<NodeInfo> Connected(IEnumerable<NodeInfo> nodes) =>
                nodes.Where(x => x.IsConnected && x.Connection?.State == HubConnectionState.Connected).ToList();
            var outbound = Connected(Globals.Nodes.Values);
            var validators = toValidators ? Connected(Globals.ValidatorNodes.Values) : new List<NodeInfo>();

            int asked = 0, took = 0, refused = 0;
            var oneTook = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            async Task Ask(NodeInfo node, string method)
            {
                try
                {
                    var answer = await node.Connection.InvokeAsync<string>(method, txSend, deadline.Token);
                    if (answer == "TFVP") Interlocked.Increment(ref refused);
                    if (!IsTake(answer)) return;
                    Interlocked.Increment(ref took);
                    oneTook.TrySetResult();
                }
                catch (Exception ex)
                {
                    ErrorLogUtility.LogError($"{method} of {txSend.Hash} to {node.NodeIP}: no answer ({ex.GetType().Name})", "P2PClient.SendTXMempoolAndHear()");
                }
            }
            // The slot is held until every ask made in it has ended (the deadline ends them), as the relays nobody waits for hold it.
            async Task AskAll(List<NodeInfo> nodes, string method, Func<CancellationToken, Task> takeSlot, Action? giveSlotBack)
            {
                if (nodes.Count == 0) return;
                try { await takeSlot(deadline.Token); }
                catch (OperationCanceledException) { return; }
                try
                {
                    Interlocked.Add(ref asked, nodes.Count);
                    await Task.WhenAll(nodes.Select(node => Ask(node, method)));
                }
                finally { giveSlotBack?.Invoke(); }
            }

            var all = Task.WhenAll(
                AskAll(outbound, "SendTxToMempool", ClientCallService.TakeRelaySlot, null), // given back by the clock
                AskAll(validators, "SendTxToMempoolVals", ValidatorNode.TakeBroadcastSlot, ValidatorNode.ReleaseBroadcastSlot));
            _ = HandToInbound(txSend, toValidators);
            await Task.WhenAny(all, oneTook.Task, VerifiedXCore.Services.NodeShutdown.Begins, Task.Delay(RelayAnswerLimit));

            // Read once: asks still under way go on and may change them.
            int tookNow = Volatile.Read(ref took), refusedNow = Volatile.Read(ref refused), askedNow = Volatile.Read(ref asked);
            _ = Rest();
            // Counted: the validators connected in to the validator hub it is pushed on. The ordinary push goes to the
            // adjudicator hub, whose clients this node does not count, so it counts none.
            return new RelayAnswers(tookNow, refusedNow, Math.Max(0, askedNow - tookNow - refusedNow),
                toValidators ? Globals.P2PValDict.Count : 0, outbound.Count + validators.Count - askedNow);

            // Peers whose slot did not come free before the deadline are relayed to as every other transaction is, on the queue
            // with no deadline, so a send that waited too long for the queue still goes out.
            async Task Rest()
            {
                await all;
                deadline.Dispose();
                if (asked < outbound.Count + validators.Count) await SendTXMempool(txSend);
            }
        }

        /// <summary>Hands a transaction to the peers connected in to this node, as <see cref="SendTXMempool"/> does.</summary>
        private static async Task HandToInbound(Transaction txSend, bool toValidators)
        {
            try { await ClientCallService.HubContext.Clients.All.SendAsync("GetMessage", "7777", txSend); }
            catch (Exception ex) { ErrorLogUtility.LogError($"Telling connected clients of {txSend.Hash} failed: {ex.Message}", "P2PClient.HandToInbound()"); }
            if (!toValidators) return;
            try { await ValidatorNode.HubContext.Clients.All.SendAsync("GetValMessage", "7777", txSend); }
            catch (Exception ex) { ErrorLogUtility.LogError($"Telling connected validators of {txSend.Hash} failed: {ex.Message}", "P2PClient.HandToInbound()"); }
        }

        #endregion

        #region Broadcast Blocks to Peers
        public static async Task BroadcastBlock(Block block)
        {
            var peersConnected = await P2PClient.ArePeersConnected();

            if (!peersConnected)
            {
                //Need peers
                Console.WriteLine("Failed to broadcast Transaction. No peers are connected to you.");
            }
            else
            {                
                foreach (var node in Globals.Nodes.Values)
                {
                    try
                    {                        
                        _ = node.InvokeAsync<bool>("ReceiveBlock", new object?[] { block }, () => new CancellationTokenSource(5000).Token, "ReceiveBlock");
                    }
                    catch (Exception ex)
                    {
                        //possible dead connection, or node is offline
                        Console.WriteLine("Error Sending Transaction. Please try again!");
                    }
                }
            }
        }
        #endregion

        #region Get Validator Status
        /// <summary>
        /// How long a call made while connecting waits for the peer's answer. The calls had no limit: against a peer that held
        /// or never answered them, the connect never finished and its connection stayed open.
        /// </summary>
        internal static TimeSpan ConnectCallTimeout = TimeSpan.FromSeconds(10); // test seam

        /// <summary>False when the peer says no or cannot answer the call; throws when it does not answer in time, which the
        /// connect counts as a failed attempt.</summary>
        private static async Task<bool> GetValidatorStatus(HubConnection hubConnection)
        {
            using var cts = new CancellationTokenSource(ConnectCallTimeout);
            try
            {
                return await hubConnection.InvokeAsync<bool>("GetValidatorStatus", cts.Token);
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { }

            return false;
        }

        #endregion

        #region Get Adjudicator Status
        private static async Task<bool> GetAdjudicatorStatus(HubConnection hubConnection)
        {
            var result = false;
            try
            {
                result = await hubConnection.InvokeAsync<bool>("GetAdjudicatorStatus");
            }
            catch { }

            return result;
        }

        #endregion

        #region Get Node Wallet Version
        /// <summary>
        /// The peer's version, or null when it cannot answer the call (a binary without it). A peer that does not answer in
        /// time throws instead: null marks the peer as an old version, and a peer only slow to answer is not one.
        /// </summary>
        private static async Task<string?> GetWalletVersion(HubConnection hubConnection)
        {
            using var cts = new CancellationTokenSource(ConnectCallTimeout);
            try
            {
                var result = await hubConnection.InvokeAsync<string>("GetWalletVersion", cts.Token);
                if (result != null)
                    return result;
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { }

            return null;
        }

        #endregion
    }
}
