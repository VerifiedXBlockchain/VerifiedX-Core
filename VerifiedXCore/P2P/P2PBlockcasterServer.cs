using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.SignalR;
using Newtonsoft.Json;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Nodes;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using System.Collections.Concurrent;

namespace VerifiedXCore.P2P
{
    public class P2PBlockcasterServer : P2PServer
    {
        // Nonce tracking for replay attack prevention
        private static readonly ConcurrentDictionary<string, long> _usedNonces = new ConcurrentDictionary<string, long>();
        private static readonly object _nonceCleanupLock = new object();
        private static DateTime _lastNonceCleanup = DateTime.UtcNow;

        // FORK-FIX: Rate-limit BANNED-IP-REJECT log messages to prevent log spam and OOM.
        // Tracks (IP -> last log time) so we only log once per IP per 5 minutes.
        private static readonly ConcurrentDictionary<string, (DateTime lastLog, int suppressedCount)> _bannedIpLogTracker = new();
        private const int BANNED_IP_LOG_INTERVAL_SECONDS = 300; // 5 minutes

        #region On Connected 
        public override async Task OnConnectedAsync()
        {
            string peerIP = null;
            try
            {
                peerIP = GetIP(Context);

                if (Globals.BannedIPs.ContainsKey(peerIP))
                {
                    // FORK-FIX: Rate-limit ban rejection logging to prevent log spam and OOM.
                    // During fork events, banned IPs reconnect every ~15 seconds, generating
                    // massive log volume that contributes to memory exhaustion.
                    var banCheckTime = DateTime.UtcNow;
                    _bannedIpLogTracker.AddOrUpdate(
                        peerIP,
                        _ =>
                        {
                            LogUtility.Log($"BANNED-IP-REJECT: Rejecting blockcaster connection from banned IP {peerIP}", "P2PBlockcasterServer.OnConnectedAsync");
                            return (banCheckTime, 0);
                        },
                        (_, existing) =>
                        {
                            if ((banCheckTime - existing.lastLog).TotalSeconds >= BANNED_IP_LOG_INTERVAL_SECONDS)
                            {
                                var suppressed = existing.suppressedCount;
                                LogUtility.Log(
                                    $"BANNED-IP-REJECT: Rejecting blockcaster connection from banned IP {peerIP}" +
                                    (suppressed > 0 ? $" ({suppressed} additional rejections suppressed since last log)" : ""),
                                    "P2PBlockcasterServer.OnConnectedAsync");
                                return (banCheckTime, 0);
                            }
                            return (existing.lastLog, existing.suppressedCount + 1);
                        });
                    Context.Abort();
                    return;
                }
                var httpContext = Context.GetHttpContext();

                if (httpContext == null)
                {
                    _ = EndOnConnect(peerIP, "httpContext is null", "httpContext is null");
                    return;
                }

                // HAL-022 Fix: Port check moved to async post-authentication to prevent DoS
                // The synchronous pre-auth port check has been removed

                var address = httpContext.Request.Headers["address"].ToString();
                var time = httpContext.Request.Headers["time"].ToString();
                var uName = httpContext.Request.Headers["uName"].ToString();
                var publicKey = httpContext.Request.Headers["publicKey"].ToString();
                var signature = httpContext.Request.Headers["signature"].ToString();
                var walletVersion = httpContext.Request.Headers["walver"].ToString();
                var nonce = httpContext.Request.Headers["nonce"].ToString();

                var ablList = Globals.ABL.ToList();

                if (ablList.Exists(x => x == address))
                {
                    BanService.BanPeer(peerIP, "Request malformed", "OnConnectedAsync");
                    await EndOnConnect(peerIP, $"ABL Detected", $"ABL Detected: {peerIP}.");
                    return;
                }

                // No longer than a node's own, as on the validators' hub, before anything of them is kept. Not the name: a
                // validator may start with one of any length, and nothing is kept of it before the signature is checked.
                var handshake = InputValidationHelper.ValidateHandshakeHeaders(address, time, "", publicKey, signature, walletVersion, nonce);
                if (!handshake.IsValid)
                {
                    _ = EndOnConnect(peerIP, "Connection rejected due to invalid handshake data format.",
                        $"Invalid handshake data: {string.Join(", ", handshake.Errors)}");
                    return;
                }

                // Validate required fields
                if (string.IsNullOrWhiteSpace(address) ||
                    string.IsNullOrWhiteSpace(time) ||
                    string.IsNullOrWhiteSpace(publicKey) ||
                    string.IsNullOrWhiteSpace(signature) ||
                    string.IsNullOrWhiteSpace(nonce))
                {
                    _ = EndOnConnect(peerIP,
                        "Connection Attempted, but missing required field(s). You are being disconnected.",
                        "Connected, but missing required field(s): " + address);
                    return;
                }

                // Safe time parsing to prevent DoS
                if (!long.TryParse(time, out var timeValue))
                {
                    _ = EndOnConnect(peerIP, "Invalid timestamp format.", "Invalid timestamp format from: " + peerIP);
                    return;
                }

                var now = TimeUtil.GetTime();
                
                // Reduced time window from 300s to 30s
                if (now - timeValue > 30)
                {
                    _ = EndOnConnect(peerIP, "Timestamp outside acceptable window.", "Timestamp outside acceptable window from: " + peerIP);
                    return;
                }

                // Prevent future timestamps (with small tolerance for clock skew)
                if (timeValue > now + 5)
                {
                    _ = EndOnConnect(peerIP, "Timestamp from future.", "Future timestamp from: " + peerIP);
                    return;
                }

                // Updated signed message to include nonce
                var SignedMessage = address + ":" + time + ":" + publicKey + ":" + nonce;

                var walletVersionVerify = WalletVersionUtility.Verify(walletVersion);

                // A2 FIX: this result was previously computed and never used.
                if (!walletVersionVerify)
                {
                    _ = EndOnConnect(peerIP,
                        "Wallet version below minimum. You are being disconnected.",
                        "Wallet version below minimum from: " + peerIP + " version: " + walletVersion);
                    return;
                }

                // A2: strict consensus-compatibility gate. Missing header = old binary → rejected.
                var consver = httpContext.Request.Headers["consver"].ToString();
                if (!ConsensusVersionGate.Check(consver))
                {
                    _ = EndOnConnect(peerIP,
                        "Consensus version mismatch. You are being disconnected.",
                        $"Consensus version mismatch from: {peerIP} (got '{consver}', need {Globals.ConsensusVersion})");
                    return;
                }

                // Address-PublicKey binding validation
                if (!ValidateAddressPublicKeyBinding(address, publicKey))
                {
                    _ = EndOnConnect(peerIP,
                        "Authentication failed. You are being disconnected.",
                        "Address-PublicKey mismatch from: " + peerIP);
                    return;
                }

                // HAL-039 Fix: Verify signature BEFORE expensive database operations
                var verifySig = SignatureService.VerifySignature(address, SignedMessage, signature);
                if (!verifySig)
                {
                    _ = EndOnConnect(peerIP,
                        "Authentication failed. You are being disconnected.",
                        "Signature verification failed from: " + peerIP);
                    return;
                }

                // Clean up expired nonces periodically
                CleanupExpiredNonces(now);

                // Check for nonce reuse (replay attack prevention). Only the signer's own nonce is kept, and it is looked up and
                // kept in one step: of several connections with the same signed headers one is let in.
                var nonceKey = $"{address}:{nonce}";
                if (!_usedNonces.TryAdd(nonceKey, now))
                {
                    _ = EndOnConnect(peerIP, "Nonce already used.", "Replay attack detected from: " + peerIP);
                    return;
                }

                // HAL-039 Fix: Only perform expensive database lookups AFTER authentication
                var stateAddress = StateData.GetSpecificAccountStateTrei(address);
                if (stateAddress == null)
                {
                    _ = EndOnConnect(peerIP,
                        "Authentication failed. You are being disconnected.",
                        "Address not found in state trie: " + address + " IP: " + peerIP);
                    return;
                }

                if (stateAddress.Balance < ValidatorService.ValidatorRequiredAmount())
                {
                    _ = EndOnConnect(peerIP,
                        "Authentication failed. You are being disconnected.",
                        $"Insufficient balance for address: " + address);
                    return;
                }

                // Registered only now that the connection has authenticated: a socket from the same IP (a shared NAT or
                // host) used to abort the session already here before its own signature was checked.
                // HUB-SPLIT (Sep 2026): own registry — see Globals.P2PCasterDict.
                var previousOnIp = ReplaceOnAddress(Globals.P2PCasterDict, peerIP, Context);
                if (previousOnIp != null && previousOnIp.ConnectionId != Context.ConnectionId)
                    previousOnIp.Abort();

                var fortisPools = new FortisPool();
                fortisPools.IpAddress = peerIP;
                fortisPools.UniqueName = uName;
                fortisPools.ConnectDate = DateTime.UtcNow;
                fortisPools.Address = address;
                fortisPools.Context = Context;
                fortisPools.WalletVersion = walletVersion;

                UpdateFortisPool(fortisPools);

                var netVal = new NetworkValidator
                {
                    Address = address,
                    IPAddress = peerIP.Replace("::ffff:", ""),
                    PublicKey = publicKey,
                    Signature = signature,
                    SignatureMessage = SignedMessage,
                    UniqueName = uName,
                    // RESTART-FIX: Direct P2P connections are authenticated via signature,
                    // so they are inherently trusted. This ensures returning validators
                    // are immediately eligible for caster promotion.
                    IsFullyTrusted = true,
                    LastSeen = TimeUtil.GetTime(),
                    FirstSeenAtHeight = Globals.LastBlock?.Height ?? 0,
                };

                // CASTER-PROMOTE-FIX: Use upsert helper instead of TryAdd.
                // TryAdd is a no-op if the address is already present, which could
                // leave a stale IsFullyTrusted=false entry from a prior gossip path,
                // silently blocking caster promotion. The helper forces trust on
                // direct authenticated connections and preserves FirstSeenAtHeight.
                NetworkValidator.UpsertTrustedOnDirectConnect(netVal);


                var netValSerialize = JsonConvert.SerializeObject(netVal);

                // HAL-022 Fix: Async port check after authentication to detect one-way validators
                // This runs asynchronously and doesn't block the handshake, preventing DoS attacks
                _ = PortCheckCacheService.CheckAndDisconnectIfClosed(
                    peerIP, 
                    Globals.ValPort, 
                    async () =>
                    {
                        try
                        {
                            await EndOnConnect(peerIP, 
                                $"Port: {Globals.ValPort} was not detected as open.", 
                                $"HAL-022: One-way validator detected - Port: {Globals.ValPort} was not detected as open for IP: {peerIP}.");
                        }
                        catch (ObjectDisposedException)
                        {
                            // Hub already disposed, connection is already gone - nothing to do
                        }
                    },
                    "P2PBlockcasterServer"
                );

                _ = Peers.UpdatePeerAsVal(peerIP, address, walletVersion, address, publicKey);
                
                // HAL-16 Fix: Replace fire-and-forget calls with reliable sender
                Clients.Caller.SendToCallerReliable("GetCasterMessage", new object[] { "1", peerIP }, 
                    "OnConnectedAsync", peerIP, 2000, false);
                Clients.SendToAllReliable("GetCasterMessage", new object[] { "3", netValSerialize }, 
                    "OnConnectedAsync", 6000, false);

            }
            catch (Exception ex)
            {
                Context?.Abort();
                ErrorLogUtility.LogError($"Unhandled exception has happend. Error : {ex.ToString()}", "P2PValidatorServer.OnConnectedAsync()");
            }

        }

        private async Task SendCasterMessageSingle(string message, string data)
        {
            await Clients.Caller.SendAsync("GetCasterMessage", message, data, new CancellationTokenSource(1000).Token);
        }
        private static void UpdateFortisPool(FortisPool pool)
        {
            var hasIpPool = Globals.FortisPool.TryGetFromKey1(pool.IpAddress, out var ipPool);
            var hasAddressPool = Globals.FortisPool.TryGetFromKey2(pool.Address, out var addressPool);

            if (hasIpPool && ipPool.Value.Context.ConnectionId != pool.Context.ConnectionId)
                ipPool.Value.Context.Abort();

            if (hasAddressPool && addressPool.Value.Context.ConnectionId != pool.Context.ConnectionId)
                addressPool.Value.Context.Abort();

            Globals.FortisPool[(pool.IpAddress, pool.Address)] = pool;
        }
        #endregion

        #region End on Connect
        public override async Task OnDisconnectedAsync(Exception? ex)
        {
            var peerIP = GetIP(Context);
            //var netVal = Globals.NetworkValidators.Where(x => x.Value.IPAddress == peerIP).FirstOrDefault();

            // HUB-SPLIT: only drop OUR registration, and only if it is still this connection —
            // a newer connection from the same IP must not be erased by a stale one closing.
            if (Globals.P2PCasterDict.TryGetValue(peerIP, out var mine) && mine.ConnectionId == Context.ConnectionId)
                Globals.P2PCasterDict.TryRemove(peerIP, out _);
            Globals.FortisPool.TryRemoveFromKey1(peerIP, out _);
            Context?.Abort();

            await base.OnDisconnectedAsync(ex);
        }

        // HANDSHAKE-VISIBILITY (Sep 2026): one rejection log per IP per interval, always on.
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> _rejectLogLast = new();
        private const int REJECT_LOG_INTERVAL_SECONDS = 60;

        private static bool ShouldLogReject(string ipAddress)
        {
            var now = Environment.TickCount64 / 1000;
            var last = _rejectLogLast.GetOrAdd(ipAddress ?? "", 0);
            if (now - last < REJECT_LOG_INTERVAL_SECONDS) return false;
            _rejectLogLast[ipAddress ?? ""] = now;
            return true;
        }

        private async Task EndOnConnect(string ipAddress, string adjMessage, string logMessage)
        {
            //await SendCasterMessageSingle("9999", adjMessage);
            // HANDSHAKE-VISIBILITY (Sep 2026): this used to log only under OptionalLogging, so a week
            // of aborted caster handshakes (the shared-dictionary collision) left NO trace on the
            // server — the client only ever saw "response ended prematurely". Always log, throttled.
            if (Globals.OptionalLogging == true || ShouldLogReject(ipAddress))
                LogUtility.Log($"HANDSHAKE-REJECT [blockcaster] {ipAddress}: {logMessage}", "Validator Connection");

            Context?.Abort();
        }

        #endregion

        #region Get Consensus Version
        // A2: lets clients verify the SERVER's consensus version after connecting
        // (headers only authenticate client→server). Old servers lack this method,
        // so the client's invoke fails → disconnect.
        public async Task<int> GetConsensusVersion()
        {
            return Globals.ConsensusVersion;
        }

        #endregion

        #region Receive Block - Receives Block and then Broadcast out.
        public async Task<bool> ReceiveBlockVal(Block nextBlock)
        {
            var arrived = Environment.TickCount64;
            try
            {
                // HAL-048 Fix: Re-enable SignalRQueue protection with block size-based cost calculation
                // HAL-16 Fix: Use Block message type to ensure blocks NEVER blocked by TXs
                // VX-19: queue cost measured locally, not the wire Size.
                return await P2PServer.SignalRQueue(Context, BlockStaging.QueueCost(nextBlock), SignalRMessageType.Block, async () =>
                {
                    // HAL-048 Fix: Add basic validation before processing
                    var callerIP = GetIP(Context);
                    
                    if (nextBlock == null)
                    {
                        ErrorLogUtility.LogError($"HAL-048 Security: Null block submission from {callerIP}", 
                            "P2PBlockcasterServer.ReceiveBlockVal()");
                        return false;
                    }

                    // HAL-048 Fix: Early block size validation to prevent DoS
                    var sizeValidation = InputValidationHelper.ValidateBlockSize(nextBlock, callerIP);
                    if (!sizeValidation.IsValid)
                    {
                        ErrorLogUtility.LogError($"HAL-048 Security: Block size validation failed from {callerIP}: {sizeValidation.ErrorMessage}", 
                            "P2PBlockcasterServer.ReceiveBlockVal()");
                        BanService.BanPeer(callerIP, "Oversized block submission", "ReceiveBlockVal");
                        return false;
                    }

                    // HAL-048 Fix: Fast pre-validation of block headers to prevent DoS attacks
                    var headerValidation = InputValidationHelper.ValidateBlockHeaders(nextBlock, callerIP);
                    if (!headerValidation.IsValid)
                    {
                        ErrorLogUtility.LogError($"HAL-048 Security: Block header validation failed from {callerIP}: {headerValidation.ErrorMessage}", 
                            "P2PBlockcasterServer.ReceiveBlockVal()");
                        
                        // For duplicate blocks, just return false - no need to ban
                        if (headerValidation.IsDuplicate)
                        {
                            return false;
                        }
                        else
                        {
                            // Ban for other validation failures (invalid version, timestamp, parent hash)
                            BanService.BanPeer(callerIP, "Invalid block header", "ReceiveBlockVal");
                            return false;
                        }
                    }

                    if (nextBlock.ChainRefId == BlockchainData.ChainRef)
                    {
                        var IP = GetIP(Context);
                        var nextHeight = Globals.LastBlock.Height + 1;
                        var currentHeight = nextBlock.Height;

                        // HAL-066 Fix: Add block to competing blocks list
                        if (currentHeight >= nextHeight)
                        {
                            // GOSSIP-GATE (Sep 2026): a live tip+1 block pushed to the caster hub must pass the
                            // same agreed-hash / majority-attestation rule as message 7 before it is staged.
                            if (currentHeight == nextHeight
                                && !await BlockcasterNode.TryAdmitLiveBlockAsCasterAsync(nextBlock, $"CasterHub.ReceiveBlockVal:{IP}"))
                                return false;

                            // VX-19: gossip pre-checks, then de-duplicated, capped staging (only tip+1; see below for blocks further ahead).
                            if (currentHeight > nextHeight)
                            {
                                _ = BlockDownloadService.GetAllBlocks();
                                return false;
                            }
                            if (!BlockcasterNode.StageGossipOrWithdrawPin(nextBlock, IP))
                                return false;

                            using (StagedBlockArrival.Count(nextBlock, IP, arrived))
                            {
                                await BlockProcessingDelay.WaitAsync(2000).ConfigureAwait(false);

                                if (Globals.LastBlock.Height < nextBlock.Height)
                                    await BlockValidatorService.ValidateBlocks();
                            }

                            if (nextHeight == currentHeight)
                            {
                                string data = "";
                                data = JsonConvert.SerializeObject(nextBlock);
                                await Clients.All.SendAsync("GetCasterMessage", "blk", data);
                            }

                            if (nextHeight < currentHeight)
                                await BlockDownloadService.GetAllBlocks();

                            return true;
                        }
                    }

                    return false;
                });
            }
            catch (NodeStateFaultException ex)
            {
                // A fault of this node's own store while it judged what the peer sent: no verdict on it, so no ban.
                ErrorLogUtility.LogError($"ReceiveBlockVal: not judged now, this node could not read its own state: {ex.Message}", "P2PBlockcasterServer.ReceiveBlockVal()");
            }
            catch (Exception ex)
            {
                // HAL-048 Fix: Log exceptions and ban peer for security-critical method
                var peerIP = GetIP(Context);
                ErrorLogUtility.LogError(
                    $"HAL-048 Security: Exception in ReceiveBlockVal from {peerIP}: {ex.Message}",
                    "P2PBlockcasterServer.ReceiveBlockVal()");
                
                BanService.BanPeer(peerIP, "Block reception error", "ReceiveBlockVal");
            }

            return false;
        }

        #endregion

        #region Send Block Height
        public async Task<long> SendBlockHeightForVals()
        {
            return Globals.LastBlock.Height;
        }

        #endregion

        #region Get IP
        private static string GetIP(HubCallerContext context)
        {
            try
            {
                var peerIP = "NA";
                var feature = context.Features.Get<IHttpConnectionFeature>();
                if (feature != null)
                {
                    if (feature.RemoteIpAddress != null)
                    {
                        peerIP = VerifiedXCore.Utilities.RemoteIp.Text(feature.RemoteIpAddress)!;
                    }
                }

                return peerIP;
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Unknown Error: {ex.ToString()}", "ConsensusServer.GetIP()");
            }

            return "0.0.0.0";
        }

        #endregion

        #region Security Helper Methods

        /// <summary>
        /// Periodically clean up expired nonces to prevent memory buildup
        /// </summary>
        private static void CleanupExpiredNonces(long currentTime)
        {
            // Only cleanup every 60 seconds to avoid performance impact
            lock (_nonceCleanupLock)
            {
                if ((DateTime.UtcNow - _lastNonceCleanup).TotalSeconds < 60)
                    return;

                _lastNonceCleanup = DateTime.UtcNow;
            }

            // Remove nonces older than 60 seconds (twice the allowed window)
            var expiredKeys = _usedNonces
                .Where(kvp => currentTime - kvp.Value > 60)
                .Select(kvp => kvp.Key)
                .ToList();

            foreach (var key in expiredKeys)
            {
                _usedNonces.TryRemove(key, out _);
            }
        }

        /// <summary>
        /// Validate that the provided address matches the public key
        /// </summary>
        private static bool ValidateAddressPublicKeyBinding(string address, string publicKey)
        {
            try
            {
                // For now, we implement basic validation
                if (string.IsNullOrWhiteSpace(address) || string.IsNullOrWhiteSpace(publicKey))
                    return false;

                return true;
            }
            catch
            {
                return false;
            }
        }

        #endregion

    }
}
