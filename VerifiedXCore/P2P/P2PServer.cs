using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.SignalR;
using Newtonsoft.Json;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Nodes;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading.Tasks;


namespace VerifiedXCore.P2P
{
    // HAL-16 Fix: Message type enum for semaphore selection
    public enum SignalRMessageType
    {
        Block,        // Highest priority - consensus critical
        Transaction,  // Medium priority - mempool operations
        Query        // Low priority - general queries
    }

    public class P2PServer : Hub
    {
        #region Broadcast methods
        private static readonly object NewPeerLock = new();

        public override async Task OnConnectedAsync()
        {            
            var peerIP = GetIP(Context);
            if (Globals.BannedIPs.ContainsKey(peerIP))
            {
                Context.Abort();
                return;
            }

            // This connection takes the address's entry in one operation; the one it replaced is closed below.
            var previousOnIp = ReplaceOnAddress(Globals.P2PPeerDict, peerIP, Context);

            //Save Peer here
            var peers = Peers.GetAll();
            var peerExist = peers.Find(x => x.PeerIP == peerIP).FirstOrDefault();
            if (peerExist == null)
            {
                // Whether we can dial it back; only a new peer's record uses the answer.
                var portOpen = await PortUtility.IsPortOpenAsync(peerIP, Globals.Port);
                // Two first connections from one address both wait above; only one saves it.
                lock (NewPeerLock)
                {
                    if (peers.FindOne(x => x.PeerIP == peerIP) == null)
                    {
                        Peers nPeer = new Peers
                        {
                            FailCount = 0,
                            IsIncoming = true,
                            IsOutgoing = portOpen,
                            PeerIP = peerIP
                        };

                        peers.InsertSafe(nPeer);
                    }
                }
            }

            if (previousOnIp != null && previousOnIp.ConnectionId != Context.ConnectionId)
            {
                previousOnIp.Abort();
            }

            await Clients.Caller.SendAsync("GetMessage", "IP", peerIP);
            await base.OnConnectedAsync();
        }

        public override async Task OnDisconnectedAsync(Exception? ex)
        {
            var peerIP = GetIP(Context);
            // Only this connection's own entry: the newer connection that replaced it keeps its place.
            Globals.P2PPeerDict.TryRemove(new KeyValuePair<string, HubCallerContext>(peerIP, Context));
        }

        #endregion

        /// <summary>
        /// Makes <paramref name="context"/> the entry for <paramref name="address"/> in <paramref name="registry"/> in one
        /// operation and returns the entry it replaced (null when there was none), which the caller closes. Two
        /// connections from one address arriving together each replace a different entry, so every one that is replaced
        /// is closed and only the last one stays.
        /// </summary>
        internal static HubCallerContext? ReplaceOnAddress(ConcurrentDictionary<string, HubCallerContext> registry, string address, HubCallerContext context)
        {
            while (true)
            {
                if (registry.TryGetValue(address, out var prior))
                {
                    if (ReferenceEquals(prior, context)) return null;
                    if (registry.TryUpdate(address, context, prior)) return prior;
                }
                else if (registry.TryAdd(address, context))
                    return null;
            }
        }

        #region GetConnectedPeerCount
        public static int GetConnectedPeerCount()
        {
            return Globals.P2PPeerDict.Count;
        }

        #endregion

        #region SignalR DOS Protection
       
        // HAL-16 Fix: New SignalRQueue with message type support
        public static async Task<T> SignalRQueue<T>(HubCallerContext context, int sizeCost, SignalRMessageType messageType, Func<Task<T>> func)
        {
            // What a hub looks up about a block a peer brings, before the block is judged, is the block's too: a store with no
            // room for more requests then neither refuses the block nor makes its header look wrong, for which the peer is banned.
            using var room = messageType == SignalRMessageType.Block ? StoreRoom.ForABlock() : null;
            var now = TimeUtil.GetMillisecondTime();
            var ipAddress = GetIP(context);
            if(Globals.AdjudicateAccount == null)
            {
                if (Globals.AdjNodes.ContainsKey(ipAddress))
                    return await func();
            }
            else
            {
                if (Globals.Nodes.ContainsKey(ipAddress))
                    return await func();
            }

            // HAL-054 Fix: Check global resource limits to prevent distributed DoS attacks
            if (Globals.GlobalConnectionCount >= Globals.MaxGlobalConnections)
            {
                throw new HubException("Server at maximum capacity. Too many global connections.");
            }

            if (Globals.PeerRequestBytes + sizeCost > MostPeerRequestBytes(messageType))
            {
                throw new HubException("Server at maximum capacity. Too much global buffer usage.");
            }

            // A transaction that waits for a place stops waiting when its connection ends: nobody hears its answer, and it holds its bytes.
            // One that finds a place is judged to its end, also when its sender has left.
            var gone = messageType == SignalRMessageType.Transaction ? context.ConnectionAborted : default;
            var call = new PeerTransactionTurns.Call(ipAddress, gone, Pushed: false);
            var source = RemoteIp.Source(ipAddress); // what it has here goes by this; a ban, and the nodes this one knows, by the address itself
            if (Globals.MessageLocks.TryGetValue(source, out var Lock))
            {
                Lock.RecordRequest(now);
                if (Lock.ConnectionCount > Globals.MaxConnectionsPerIP)
                    BanService.BanPeer(ipAddress, ipAddress + ": Connection count exceeded limit.  Peer failed to wait for responses before sending new requests.", func.Method.Name);                                        
                
                if (Lock.BufferCost + sizeCost > Globals.MaxPeerRequestBytesPerIP)
                {
                    throw new HubException("Too much buffer usage.  Message was dropped.");
                }

                return await SignalRQueue(Lock, sizeCost, messageType, func, call);
            }
            else
            {
                var newLock = new MessageLock { BufferCost = 0, LastRequestTime = now, DelayLevel = 0, ConnectionCount = 0 };
                if (Globals.MessageLocks.TryAdd(source, newLock))
                    return await SignalRQueue(newLock, sizeCost, messageType, func, call);
                else
                {
                    Lock = Globals.MessageLocks[source];
                    Lock.RecordRequest(now);

                    return await SignalRQueue(Lock, sizeCost, messageType, func, call);
                }
            }
        }

        /// <summary>
        /// A transaction that a node this one has dialled pushes to it: judged by <paramref name="judge"/>, which answers as a hub method does, at the
        /// places and in the bytes the node's address has for those it sends to the hubs. It hears no answer, so none is held, and one there is
        /// no room for is left out: other peers bring it too.
        /// </summary>
        internal static async Task TakePushed(string? address, string data, Func<Task<string>> judge)
        {
            var held = Globals.MessageLocks.GetOrAdd(RemoteIp.Source(address ?? ""), _ => new MessageLock()); // a push does not raise the pace of its hub calls
            Interlocked.Exchange(ref held.LastRequestTime, TimeUtil.GetMillisecondTime());
            var cost = TextQueueCost(data);
            if (cost > Globals.MaxPushedBytesPerIP - Volatile.Read(ref held.BufferCost)) return;
            try { await SignalRQueue(held, cost, SignalRMessageType.Transaction, judge, new PeerTransactionTurns.Call(address ?? "", default, Pushed: true)); }
            catch (HubException) { }
        }

        // Legacy overload for backward compatibility - defaults to Query type
        public static async Task<T> SignalRQueue<T>(HubCallerContext context, int sizeCost, Func<Task<T>> func)
        {
            return await SignalRQueue(context, sizeCost, SignalRMessageType.Query, func);
        }

        /// <summary>
        /// Queue cost of a received transaction: every text field the hub decoded, not only Data, at the two bytes
        /// a character its decoded text takes, so the cost follows the memory the request holds while it waits.
        /// </summary>
        public static int TransactionQueueCost(Transaction? tx)
        {
            if (tx == null)
                return 1024;
            long size = 1024L + 2L * ((long)(tx.Data?.Length ?? 0) + (tx.Hash?.Length ?? 0) + (tx.ToAddress?.Length ?? 0)
                + (tx.FromAddress?.Length ?? 0) + (tx.Signature?.Length ?? 0));
            return (int)Math.Min(int.MaxValue, size);
        }

        /// <summary>
        /// Queue cost of a text a peer sent as an argument: the two bytes a character its decoded text takes, and the
        /// request's own 1,024, as <see cref="TransactionQueueCost"/> counts a transaction's text.
        /// </summary>
        public static int TextQueueCost(string? text) => (int)Math.Min(int.MaxValue, 1024L + 2L * (text?.Length ?? 0));

        /// <summary>Queue cost of a list of texts a peer sent as an argument: each text's, and 64 bytes an entry for the list's own.</summary>
        public static int TextQueueCost(IEnumerable<string?>? texts)
        {
            long size = 1024;
            foreach (var text in texts ?? Enumerable.Empty<string?>())
                size += 64 + 2L * (text?.Length ?? 0);
            return (int)Math.Min(int.MaxValue, size);
        }

        /// <summary>
        /// Atomically adds a request's cost to its peer's budget and to the peer hubs' total, or throws without
        /// charging either when one of them would be exceeded. The caller releases the cost when the request ends.
        /// </summary>
        private static void ReserveBufferCost(MessageLock Lock, int sizeCost, SignalRMessageType messageType)
        {
            if (sizeCost < 0)
                throw new HubException("Too much buffer usage.  Message was dropped.");

            int current;
            do
            {
                current = Volatile.Read(ref Lock.BufferCost);
                if (sizeCost > Globals.MaxPeerRequestBytesPerIP - current)
                    throw new HubException("Too much buffer usage.  Message was dropped.");
            }
            while (Interlocked.CompareExchange(ref Lock.BufferCost, current + sizeCost, current) != current);

            if (Interlocked.Add(ref Globals.PeerRequestBytes, sizeCost) > MostPeerRequestBytes(messageType))
            {
                Interlocked.Add(ref Globals.PeerRequestBytes, -sizeCost);
                Interlocked.Add(ref Lock.BufferCost, -sizeCost);
                throw new HubException("Server at maximum capacity. Too much global buffer usage.");
            }
        }

        /// <summary>What the requests of every address together may hold for one of this kind to be let in: a part is kept for blocks.</summary>
        private static long MostPeerRequestBytes(SignalRMessageType messageType) =>
            Globals.MaxPeerRequestBytesAllIPs - (messageType == SignalRMessageType.Block ? 0 : Globals.PeerRequestBytesForBlocks);

        /// <summary>Whether a hub method's answer to a transaction says it was not taken: anything but that it was added to the mempool or is in it.</summary>
        private static bool WasNotTaken(object? answer) => answer is null || answer is string and not ("ATMP" or "AIMP");

        /// <summary>Only a refused transaction keeps its place beside a block. All places return on exit.</summary>
        private static void FreeLater(SemaphoreSlim place, long pauseMs, bool known = false)
        {
            lock (KeptPlaces)
            {
                KeptPlaces.Add((place, Environment.TickCount64 + Math.Max(0, pauseMs), known));
                if (_lookingAtPlaces) return;
                _lookingAtPlaces = true;
            }
            _ = Task.Run(FreeThoseDueAsync);
        }

        private static readonly List<(SemaphoreSlim Place, long Due, bool Known)> KeptPlaces = new();
        private static bool _lookingAtPlaces;

        /// <summary>One look for all the kept places: many addresses have thousands together.</summary>
        private static async Task FreeThoseDueAsync()
        {
            const int shortLookMs = 25;
            var lookMs = shortLookMs;
            while (true)
            {
                var runs = await NodeShutdown.WaitAsync(TimeSpan.FromMilliseconds(lookMs));
                lock (KeptPlaces)
                {
                    var now = Environment.TickCount64;
                    lookMs = 100;
                    var due = now - (BlockValidatorService.BlockUnderWay ? MessageLock.RefusedPlaceBlockMs : 0);
                    KeptPlaces.RemoveAll(kept =>
                    {
                        if (kept.Known) lookMs = shortLookMs;
                        if (runs && kept.Due > (kept.Known ? now : due)) return false;
                        try { kept.Place.Release(); } catch (SemaphoreFullException) { }
                        return true;
                    });
                    if (KeptPlaces.Count > 0) continue;
                    _lookingAtPlaces = false;
                    return;
                }
            }
        }

        private static async Task<T> SignalRQueue<T>(MessageLock Lock, int sizeCost, SignalRMessageType messageType, Func<Task<T>> func, PeerTransactionTurns.Call call)
        {
            // HAL-16 Fix: Select appropriate semaphore based on message type
            // This prevents TXs from blocking blocks - critical for chain health
            var semaphore = messageType switch
            {
                SignalRMessageType.Block => Lock.BlockSemaphore,       // Highest priority - never blocked by TXs
                SignalRMessageType.Transaction => Lock.TxSemaphore,     // Allow 3 concurrent TXs
                SignalRMessageType.Query => Lock.QuerySemaphore,        // General operations
                _ => Lock.QuerySemaphore
            };

            // The cost is charged before the request waits for its slot: a waiting request already holds its
            // decoded payload, so it counts against the per-peer and global budgets like a running one.
            ReserveBufferCost(Lock, sizeCost, messageType);

            // The delay runs from the request's arrival, so the time it waits for a slot counts toward it. Started once the
            // slot was taken, a burst's later requests waited out every earlier batch's delay before their own and passed
            // the caller's timeout. A block is never held: the peer's other traffic raises its level, and a block held
            // behind its transactions reached the validators late or not at all. Its single slot and the budgets still bound it.
            var delayMs = messageType == SignalRMessageType.Block || call.Pushed ? 0 : Lock.DelayMs;
            var held = delayMs == 0 ? Task.CompletedTask : Task.Delay(delayMs);

            T Result = default;
            try { if (!semaphore.Wait(0)) await semaphore.WaitAsync(call.Gone); }
            catch (OperationCanceledException)
            {
                Interlocked.Add(ref Lock.BufferCost, -sizeCost);
                Interlocked.Add(ref Globals.PeerRequestBytes, -sizeCost);
                return Result;
            }
            var begun = Environment.TickCount64;
            var known = false;
            try
            {
                Interlocked.Increment(ref Lock.ConnectionCount);
                
                // HAL-054 Fix: Track global resources
                if (!call.Pushed) Interlocked.Increment(ref Globals.GlobalConnectionCount);

                PeerTransactionTurns.Serving.Value = call;
                Result = await func();
                known = messageType == SignalRMessageType.Transaction && Result is "AIMP";
            }
            catch (Exception ex)
            {
                // Was catch{}: handler failures vanished, hiding faults on the unauthenticated hub.
                ErrorLogUtility.LogError($"SignalRQueue handler failed ({messageType}): {ex.Message}", "P2PServer.SignalRQueue()");
            }
            finally
            {
                // For a payment already here the pause runs alongside the reply delay. Otherwise a batch
                // waits for the first replies and then for each pause. Its bytes stay charged until the reply.
                if (!known) await held;
                Interlocked.Decrement(ref Lock.ConnectionCount);
                if (!call.Pushed) Interlocked.Decrement(ref Globals.GlobalConnectionCount);
                var elapsed = Environment.TickCount64 - begun;
                if (known)
                {
                    FreeLater(semaphore, MessageLock.KnownPlaceMs - elapsed, known: true);
                    await held;
                }
                Interlocked.Add(ref Lock.BufferCost, -sizeCost);
                Interlocked.Add(ref Globals.PeerRequestBytes, -sizeCost);
                if (!known)
                {
                    if (messageType == SignalRMessageType.Transaction && WasNotTaken(Result))
                        FreeLater(semaphore, MessageLock.RefusedPlaceMs - elapsed);
                    else
                        semaphore.Release();
                }
            }
                        
            return Result;            
        }

        #endregion

        #region Receive Block
        public async Task<bool> ReceiveBlock(Block nextBlock)
        {
            var arrived = Environment.TickCount64;
            try
            {
                // HAL-16 Fix: Use Block semaphore to ensure blocks are NEVER blocked by TXs
                // VX-19: the queue cost is measured locally (the wire Size was trusted; a negative value credited the budget).
                return await SignalRQueue(Context, BlockStaging.QueueCost(nextBlock), SignalRMessageType.Block, async () =>
                {

                    if (nextBlock != null && nextBlock.ChainRefId == BlockchainData.ChainRef)
                    {
                        var IP = GetIP(Context);
                        var nextHeight = Globals.LastBlock.Height + 1;
                        var currentHeight = nextBlock.Height;

                        // VX-19: a block ahead of tip+1 is never staged (it used to be held forever — ValidateBlocks only
                        // evicts heights below the tip). It only tells us we are behind: start the normal downloader,
                        // which fetches from peers and validates in order.
                        if (currentHeight > nextHeight)
                        {
                            _ = BlockDownloadService.GetAllBlocks();
                            return false;
                        }

                        if (currentHeight == nextHeight)
                        {
                            // GOSSIP-GATE (Sep 2026): on a caster, a live tip+1 block from the general hub must pass
                            // the same agreed-hash / majority-attestation rule as message 7 before it is staged.
                            if (!await BlockcasterNode.TryAdmitLiveBlockAsCasterAsync(nextBlock, $"P2PHub.ReceiveBlock:{IP}"))
                                return false;

                            // VX-19: header hash, signature, version, local size and known producer; then de-duplicated,
                            // capped staging. A block that fails is neither staged nor re-gossiped.
                            if (!BlockcasterNode.StageGossipOrWithdrawPin(nextBlock, IP))
                                return false;

                            using (StagedBlockArrival.Count(nextBlock, IP, arrived))
                                await BlockValidatorService.ValidateBlocks();

                            string data = "";
                            data = JsonConvert.SerializeObject(nextBlock);
                            await Clients.All.SendAsync("GetMessage", "blk", data);

                            return true;
                        }
                    }

                    return false;
                });
            }
            catch { }

            return false;            
        }

        #endregion

        #region Ping Peers
        public async Task<string> PingPeers()
        {
            return await SignalRQueue(Context, 1024, async () => {
                var peerIP = GetIP(Context);

                var peerDB = Peers.GetAll();

                var peer = peerDB.FindOne(x => x.PeerIP == peerIP);

                if (peer == null)
                {
                    //this does a ping back on the peer to see if it can also be an outgoing node.
                    var result = await P2PClient.PingBackPeer(peerIP);

                    Peers nPeer = new Peers
                    {
                        FailCount = 0,
                        IsIncoming = true,
                        IsOutgoing = result,
                        PeerIP = peerIP
                    };

                    peerDB.InsertSafe(nPeer);
                }
                return "HelloPeer";
            });
        }

        public async Task<string> PingBackPeer()
        {
            return await SignalRQueue(Context, 1024, async () =>
            {
                return "HelloBackPeer";
            });
        }

        #endregion

        #region Send Block Height
        public async Task<long> SendBlockHeight()
        {
            return Globals.LastBlock.Height;
        }

        #endregion

        #region Send Adjudicator
        public async Task<Adjudicators> SendLeadAdjudicator()
        {
            return await SignalRQueue(Context, 128, async () =>
            {
                var leadAdj = Globals.LeadAdjudicator;
                if (leadAdj == null)
                {
                    leadAdj = Adjudicators.AdjudicatorData.GetLeadAdjudicator();
                }

                return leadAdj;
            });
        }

        #endregion

        #region Send Block Span

        public async Task<long?> SendBlockSpan(long startHeight, long cumulativeBuffer)
        {
            // VX-09: the byte budget is caller-supplied; clamp it so the span it produces is one this node
            // will actually serve from SendBlockList.
            // VX-09 (follow-up): the span query walks block documents, so it takes a serve slot like its siblings
            // (2 per IP, 16 in total); it was the one block-serving hub method without a concurrency cap.
            using var slot = await BlockServeLimits.TryEnterAsync(GetIP(Context), TimeSpan.FromSeconds(2));
            if (slot == null)
                return null;
            var blockSpan = await Blockchain.GetBlockSpan(startHeight, BlockServeLimits.ClampByteBudget(cumulativeBuffer));

            if (blockSpan == null)
                return null;

            return blockSpan.Value.Item2;
        }

        #endregion

        #region Send Block List
        public async Task<string> SendBlockList(long startHeight, long endHeight)
        {
            var peerIP = GetIP(Context);

            // VX-09: validate and clamp the range (end >= start, at most MaxBlocksPerList, never past the tip),
            // bound the reply bytes while building it, and cap concurrent builds per peer and in total. It used
            // to materialise any caller-named range — 0..long.MaxValue returned the whole chain.
            var range = BlockServeLimits.ClampRange(startHeight, endHeight, Globals.LastBlock.Height);
            if (range == null)
                return "0";

            using var slot = await BlockServeLimits.TryEnterAsync(peerIP, TimeSpan.FromSeconds(2));
            if (slot == null)
                return "0";

            var (json, count) = BlockServeLimits.BuildListJson(range.Value.Start, range.Value.End, BlockchainData.GetBlockByHeight);
            if (count > 0)
            {
                var blockListJsonCompressed = json.ToCompress();
                return blockListJsonCompressed;
            }
            else
            {
                return "0";
            }
        }

        #endregion

        #region Send Block
        //Send Block to client from p2p server
        public async Task<Block?> SendBlock(long currentBlock)
        {
            try
            {
                //return await SignalRQueue(Context, 1179648, async () =>
                //{
                //    var peerIP = GetIP(Context);

                //    var message = "";
                //    var nextBlockHeight = currentBlock + 1;
                //    var nextBlock = BlockchainData.GetBlockByHeight(nextBlockHeight);

                //    if (nextBlock != null)
                //    {
                //        return nextBlock;
                //    }
                //    else
                //    {
                //        return null;
                //    }
                //});
                var peerIP = GetIP(Context);

                // VX-09: cap concurrent block serving per peer and in total (the hub allows 200 parallel
                // invocations per connection). Not the SignalRQueue: its sub-second delay escalation would
                // throttle the one-block-at-a-time V1 downloader.
                using var slot = await BlockServeLimits.TryEnterAsync(peerIP, TimeSpan.FromSeconds(2));
                if (slot == null)
                    return null;

                var message = "";
                var nextBlockHeight = currentBlock + 1;
                var nextBlock = BlockchainData.GetBlockByHeight(nextBlockHeight);

                if (nextBlock != null)
                {
                    return nextBlock;
                }
                else
                {
                    return null;
                }
            }
            catch { }

            return null;
            
        }

        #endregion

        #region Send to Mempool
        public async Task<string> SendTxToMempool(Transaction txReceived)
        {
            try
            {
                // HAL-16 Fix: Use Transaction semaphore (allows 3 concurrent TXs, never blocks blocks)
                return await SignalRQueue(Context, TransactionQueueCost(txReceived), SignalRMessageType.Transaction, async () =>
                {
                    // A peer's transaction: only validators check vBTC owner deposits against Electrum.
                    using var electrumScope = VerifiedXCore.Bitcoin.Services.ElectrumCheckScope.Enter(VerifiedXCore.Bitcoin.Services.ElectrumCheckMode.PeerAdmission);
                    // Evidence refused for good costs its relayer (EvidenceAdmission).
                    using var evidenceVerdict = EvidenceAdmission.Watch();
                    var result = "";

                    var ablList = Globals.ABL.ToList();
                    if (ablList.Exists(x => x == txReceived.FromAddress))
                        return "TFVP";

                    var mempool = TransactionData.GetPool();
                    if (TransactionData.PoolHasMoreThan(mempool, 0))
                    {
                        var txFound = mempool.FindOne(x => x.Hash == txReceived.Hash);
                        if (txFound == null)
                        {
                            var isTxStale = await TransactionData.IsTxTimestampStale(txReceived);
                            if (!isTxStale)
                            {
                                var twSkipVerify = txReceived.TransactionType == TransactionType.TKNZ_WD_OWNER ? true : false;
                                var received = await TransactionData.AdmitReceived(txReceived, mempool, twSkipVerify); //sends tx to connected peers
                                if (received.Verified == false)
                                {
                                    EvidenceAdmission.PenaliseRelayer(GetIP(Context), txReceived, evidenceVerdict, "P2PServer.SendTxToMempool()");
                                    try
                                    {
                                        ErrorLogUtility.LogError($"TX Failed From Remote Node: {received.Why}", "P2PServer.SendTxToMempool()-3");
                                        TransactionData.RemoveRefusedFromPool(mempool, txReceived, received.Why); // only the row identical to this copy
                                    }
                                    catch (Exception ex)
                                    {
                                        //delete failed
                                    }
                                    return "TFVP";
                                }
                                if (received.Stands)
                                {
                                    // HAL-071 Fix: fee floor and mempool caps
                                    if (!received.Admitted)
                                    {
                                        VerifiedXCore.Privacy.MempoolNullifierTracker.ReleaseClaimsIfNotPooled(txReceived.Hash); // verified but not pooled: claims nothing (round 32)
                                        return "TFVP";
                                    }

                                
                                    // HAL-16 Fix: Broadcast guard - check if we should broadcast
                                    // Store broadcast decision but DON'T execute yet (release semaphore first)
                                    bool shouldBroadcast = false;
                                    if(!string.IsNullOrEmpty(Globals.ValidatorAddress))
                                    {
                                        var now = TimeUtil.GetTime();
                                    
                                        if (Globals.TxLastBroadcastTime.TryGetValue(txReceived.Hash, out var lastBroadcastTime))
                                        {
                                            // Allow rebroadcast only if it's been > 30 seconds
                                            if (now - lastBroadcastTime > 30)
                                            {
                                                shouldBroadcast = true;
                                                Globals.TxLastBroadcastTime[txReceived.Hash] = now;
                                            }
                                            else
                                            {
                                                if (Globals.OptionalLogging)
                                                {
                                                    LogUtility.Log($"TX {txReceived.Hash.Substring(0, 8)}... skip broadcast (last: {now - lastBroadcastTime}s ago)", 
                                                        "BroadcastThrottle");
                                                }
                                            }
                                        }
                                        else
                                        {
                                            // First time, broadcast it
                                            shouldBroadcast = true;
                                            Globals.TxLastBroadcastTime.TryAdd(txReceived.Hash, now);
                                        }
                                    }
                                
                                    // HAL-16 Fix: Schedule broadcast AFTER semaphore release (fire-and-forget)
                                    // This prevents broadcasts from blocking TX processing or block reception
                                    if (shouldBroadcast)
                                    {
                                        var txToBroadcast = txReceived; // Capture for closure
                                        _ = Task.Run(() => ValidatorNode.Broadcast("7777", txToBroadcast, "SendTxToMempoolVals"));
                                    }
                                
                                    return "ATMP";//added to mempool
                                }
                                else
                                {
                                    VerifiedXCore.Privacy.MempoolNullifierTracker.ReleaseClaimsIfNotPooled(txReceived.Hash); // verified but not pooled: claims nothing (round 32)
                                    try
                                    {
                                        ErrorLogUtility.LogError($"TX Failed From Remote Node. {received.Why}", "P2PServer.SendTxToMempool()-1");
                                        TransactionData.RemoveRefusedFromPool(mempool, txReceived); // only the row identical to this copy
                                    }
                                    catch (Exception ex)
                                    {
                                        //delete failed
                                    }
                                    return "TFVP"; //transaction failed verification process
                                }
                            }


                        }
                        else
                        {
                            // VX-06: the received object is untrusted — only its Hash matched a stored TX. Every
                            // decision here uses the STORED transaction (txFound). Staleness used to be evaluated
                            // on the received Timestamp, so a forged object with a victim's hash and an old
                            // timestamp deleted the victim's pending TX from every node.
                            var isTxStale = await TransactionData.IsTxTimestampStale(txFound);
                            if (!isTxStale)
                            {
                                var isCraftedIntoBlock = await TransactionData.HasTxBeenCraftedIntoBlock(txFound);
                                if (isCraftedIntoBlock)
                                {
                                    try
                                    {
                                        mempool.DeleteManySafe(x => x.Hash == txFound.Hash);// tx has been crafted into block. Remove.
                                        TransactionData.ReleasePrivateMempoolNullifiersForTx(txFound.Hash);
                                    }
                                    catch (Exception ex)
                                    {
                                        //delete failed
                                    }
                                }

                                return "AIMP"; //already in mempool
                            }
                            else
                            {
                                try
                                {
                                    mempool.DeleteManySafe(x => x.Hash == txFound.Hash);// tx has been crafted into block. Remove.
                                    TransactionData.ReleasePrivateMempoolNullifiersForTx(txFound.Hash);
                                }
                                catch (Exception ex)
                                {
                                    //delete failed
                                }
                            }

                        }
                    }
                    else
                    {
                        var isTxStale = await TransactionData.IsTxTimestampStale(txReceived);
                        if (!isTxStale)
                        {
                            var received = await TransactionData.AdmitReceived(txReceived, mempool);
                            if (!received.Verified)
                            {
                                EvidenceAdmission.PenaliseRelayer(GetIP(Context), txReceived, evidenceVerdict, "P2PServer.SendTxToMempool()");
                                try
                                {
                                    ErrorLogUtility.LogError($"TX Failed From Remote Node: {received.Why}", "P2PServer.SendTxToMempool()-4");
                                    TransactionData.RemoveRefusedFromPool(mempool, txReceived, received.Why); // only the row identical to this copy
                                }
                                catch { }

                                return "TFVP";
                            }
                            if (received.Stands)
                            {
                                // HAL-071 Fix: fee floor and mempool caps
                                if (!received.Admitted)
                                {
                                    VerifiedXCore.Privacy.MempoolNullifierTracker.ReleaseClaimsIfNotPooled(txReceived.Hash); // verified but not pooled: claims nothing (round 32)
                                    return "TFVP";
                                }

                                
                                // HAL-16 Fix: Broadcast guard - check if we should broadcast
                                // Store broadcast decision but DON'T execute yet (release semaphore first)
                                bool shouldBroadcast = false;
                                if (!string.IsNullOrEmpty(Globals.ValidatorAddress))
                                {
                                    var now = TimeUtil.GetTime();
                                    
                                    if (Globals.TxLastBroadcastTime.TryGetValue(txReceived.Hash, out var lastBroadcastTime))
                                    {
                                        // Allow rebroadcast only if it's been > 30 seconds
                                        if (now - lastBroadcastTime > 30)
                                        {
                                            shouldBroadcast = true;
                                            Globals.TxLastBroadcastTime[txReceived.Hash] = now;
                                        }
                                        else
                                        {
                                            if (Globals.OptionalLogging)
                                            {
                                                LogUtility.Log($"TX {txReceived.Hash.Substring(0, 8)}... skip broadcast (last: {now - lastBroadcastTime}s ago)", 
                                                    "BroadcastThrottle");
                                            }
                                        }
                                    }
                                    else
                                    {
                                        // First time, broadcast it
                                        shouldBroadcast = true;
                                        Globals.TxLastBroadcastTime.TryAdd(txReceived.Hash, now);
                                    }
                                }
                                
                                // HAL-16 Fix: Schedule broadcast AFTER semaphore release (fire-and-forget)
                                // This prevents broadcasts from blocking TX processing or block reception
                                if (shouldBroadcast)
                                {
                                    var txToBroadcast = txReceived; // Capture for closure
                                    _ = Task.Run(() => ValidatorNode.Broadcast("7777", txToBroadcast, "SendTxToMempoolVals"));
                                }
                                
                                return "ATMP";//added to mempool
                            }
                            else
                            {
                                VerifiedXCore.Privacy.MempoolNullifierTracker.ReleaseClaimsIfNotPooled(txReceived.Hash); // verified but not pooled: claims nothing (round 32)
                                try
                                {
                                    ErrorLogUtility.LogError($"TX Failed From Remote Node. {received.Why}", "P2PServer.SendTxToMempool()-2");
                                    TransactionData.RemoveRefusedFromPool(mempool, txReceived); // only the row identical to this copy
                                }
                                catch { }

                                return "TFVP"; //transaction failed verification process
                            }
                        }

                    }

                    return "";
                });
            }
            catch { }

            return "TFVP";
        }

        #endregion

        #region Get Masternodes
        public async Task<List<Validators>?> GetMasternodes(int valCount)
        {
            return await SignalRQueue(Context, 65536, async () =>
            {
                var validatorList = Validators.Validator.GetAll();
                var validatorListCount = validatorList.Count();

                if (validatorListCount == 0)
                {
                    return null;
                }
                else
                {
                    return validatorList.FindAll().ToList();
                }
            });
        }

        #endregion

        #region Send Banned Addresses
        public async Task<List<Validators>?> GetBannedMasternodes()
        {
            return await SignalRQueue(Context, 65536, async () =>
            {
                var validatorList = Validators.Validator.GetAll();
                var validatorListCount = validatorList.Count();

                if (validatorListCount == 0)
                {
                    return null;
                }
                else
                {
                    var bannedNodes = validatorList.FindAll().Where(x => x.FailCount >= 10).ToList();
                    if (bannedNodes.Count() > 0)
                    {
                        return bannedNodes;
                    }
                }

                return null;
            });
        }
        #endregion 

        #region Check Masternode
        public async Task<bool> MasternodeOnline()
        {
            return await SignalRQueue(Context, 128, async () =>
            {
                return true;
            });
        }

        #endregion

        #region Seed node check
        public async Task<string> SeedNodeCheck()
        {
            return await SignalRQueue(Context, 1024, async () =>
            {
                //do check for validator. if yes return val otherwise return Hello.
                var validators = Validators.Validator.GetAll();
                var isValidator = !string.IsNullOrEmpty(Globals.ValidatorAddress) ? true : false;

                if (isValidator)
                    return "HelloVal";

                return "Hello";
            });
        }
        #endregion

        #region Get IP

        private static string GetIP(HubCallerContext context)
        {
            var feature = context.Features.Get<IHttpConnectionFeature>();            
            var peerIP = VerifiedXCore.Utilities.RemoteIp.Text(feature.RemoteIpAddress)!;

            return peerIP;
        }

        #endregion

        #region Get Validator Status
        public async Task<bool> GetValidatorStatus()
        
        {
            return await SignalRQueue(Context, bool.FalseString.Length, async () => !string.IsNullOrEmpty(Globals.ValidatorAddress));
        }

        #endregion

        #region Get Wallet Version
        public async Task<string> GetWalletVersion()
        {
            return await SignalRQueue(Context, Globals.CLIVersion.Length, async () => Globals.CLIVersion);
        }

        #endregion

        #region Send Peers (Peer Discovery)
        /// <summary>
        /// Returns a JSON array of up to 20 random peer IPs from this node's Peers DB.
        /// Used by non-validator nodes to discover additional peers via gossip.
        /// Only returns peers marked as IsOutgoing (known to have open ports).
        /// </summary>
        public async Task<string> SendPeers()
        {
            return await SignalRQueue(Context, 2048, async () =>
            {
                try
                {
                    var peerDB = Peers.GetAll();
                    var rnd = new Random();
                    var peers = peerDB.Find(x => x.IsOutgoing == true && x.FailCount < 3)
                        .ToArray()
                        .OrderBy(x => rnd.Next())
                        .Take(20)
                        .Select(x => x.PeerIP)
                        .ToList();

                    return JsonConvert.SerializeObject(peers);
                }
                catch
                {
                    return "[]";
                }
            });
        }

        #endregion

    }
}
