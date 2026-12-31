using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.P2P;
using VerifiedXCore.Utilities;
using Spectre.Console;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Threading.Tasks;

namespace VerifiedXCore.Services
{
    public class BlockDownloadService
    {
        // HAL-066 Fix: Track competing blocks at each height for fork-choice resolution
        public static ConcurrentDictionary<long, List<(Block block, string IPAddress)>> BlockDict = 
            new ConcurrentDictionary<long, List<(Block, string)>>();

        public const int MaxDownloadBuffer = 52428800;
        public const long MaxBlockRequestBuffer = 1048576;

        /// <summary>
        /// HAL-066 Fix: Deterministic fork-choice rule - selects block with lowest hash
        /// when multiple valid blocks exist at the same height
        /// </summary>
        public static Block? SelectCanonicalBlock(List<(Block block, string IPAddress)> competingBlocks)
        {
            if (competingBlocks == null || competingBlocks.Count == 0)
                return null;
            
            if (GenesisRules.Selected && competingBlocks.Any(b => b.block?.Height == 0))
            {
                competingBlocks = competingBlocks.Where(b => b.block != null && GenesisRules.Refusal(b.block) == null).ToList();
                if (competingBlocks.Count == 0) return null;
            }
            if (competingBlocks.Count == 1)
                return competingBlocks[0].block;

            // At the end of a term the block that carries the election is certified and so is the ended committee's: only one is taken.
            if (TermEnd.Waiting && competingBlocks.Where(b => b.block != null && TermEnd.BlockRefusal(b.block) == null).ToList() is { Count: > 0 } follow)
                competingBlocks = follow;

            // A caster takes the block it agreed on, then a block with a valid committee certificate. "Lowest hash" alone
            // picked a peer's uncertified block over the agreed one at the mainnet fork (7,414,815: 71aa… < 8d0b…).
            var height = competingBlocks[0].block?.Height ?? -1;
            if (Globals.IsBlockCaster && Globals.CasterApprovedBlockHashDict.TryGetValue(height, out var approved) && !string.IsNullOrEmpty(approved))
            {
                var agreed = competingBlocks.FirstOrDefault(b => b.block?.Hash == approved).block;
                if (agreed != null) return agreed;
            }
            var certified = competingBlocks
                .Where(b => b.block != null && ConsensusCertificateVerifier.HasValidCertificate(b.block))
                .OrderBy(b => b.block.Hash, StringComparer.Ordinal)
                .Select(b => b.block)
                .FirstOrDefault();
            if (certified != null) return certified;

            // Fork-choice rule: Select block with lowest hash value (deterministic across all nodes)
            var selectedBlock = competingBlocks
                .OrderBy(b => b.block.Hash, StringComparer.Ordinal)
                .First()
                .block;
            
            if (Globals.OptionalLogging)
            {
                ErrorLogUtility.LogError(
                    $"HAL-066: Fork detected at height {selectedBlock.Height}. " +
                    $"Selected block {selectedBlock.Hash} from {competingBlocks.Count} competing candidates.",
                    "BlockDownloadService.SelectCanonicalBlock()");
            }
            
            return selectedBlock;
        }

        public static async Task GetAllBlocksV2()
        {
            try
            {
                if (Globals.BlocksDownloadV2Slim.CurrentCount == 0)
                {
                    await Task.Delay(1000);
                    return;
                }

                var stopwatch1 = new Stopwatch();
                stopwatch1.Start();
                    
                await Globals.BlocksDownloadV2Slim.WaitAsync();
                _abortRequested = false;
                long lastProgressHeight = Globals.LastBlock.Height;
                long lastProgressTime = TimeUtil.GetTime();
                var coolDownTime = TimeUtil.GetTime();
                long blockStart = 0;
                while (Globals.LastBlock.Height < P2PClient.MaxHeight() || P2PClient.MaxHeight() == -1)
                {
                    if (ShouldExitLoop(ref lastProgressHeight, ref lastProgressTime, "GetAllBlocksV2"))
                        break;

                    //set the  next block height
                    var heightToDownload = Globals.LastBlock.Height + 1;
                    var blockBag = new ConcurrentBag<(Block, string)>();
                    ConcurrentDictionary<NodeInfo, (long, long)?> NodeDict = new ConcurrentDictionary<NodeInfo, (long, long)?>();
                    //Get the nodes who have the height I need.
                    var heightsFromNodes = Globals.Nodes.Values.Where(x => x.NodeHeight >= heightToDownload && x.IsConnected && RecoverySourcePolicy.IsEligible(x)).ToArray();

                    if (!heightsFromNodes.Any())
                    {
                        //Failed to find any heights above mine. Checking again and continuing. 
                        await Task.Delay(20);
                        P2PClient.UpdateMaxHeight(Globals.Nodes.Values.Max(x => (long?)x.NodeHeight) ?? -1);
                        continue;
                    }

                    foreach (var node in heightsFromNodes)
                    {
                        if (node.NodeIP == "142.147.96.212")
                        {
                            //test
                        }

                        if (blockStart != 0)
                        {
                            if(blockStart != Globals.LastBlock.Height)
                                blockStart = Globals.LastBlock.Height;
                            var maxBlockHeight = await P2PClient.GetBlockSpan(blockStart, MaxBlockRequestBuffer, node);
                            if (maxBlockHeight != null)
                            {
                                (long, long) blockSpan = (blockStart, maxBlockHeight.Value);
                                NodeDict.TryAdd(node, blockSpan);
                                blockStart = (blockSpan.Item2 + 1);
                            }
                        }
                        else
                        {
                            var maxBlockHeight = await P2PClient.GetBlockSpan(heightToDownload, MaxBlockRequestBuffer, node);
                            if (maxBlockHeight != null)
                            {
                                (long, long) blockSpan = (heightToDownload, maxBlockHeight.Value);
                                NodeDict.TryAdd(node, blockSpan);
                                blockStart = (blockSpan.Item2 + 1);
                            }
                        }
                    }

                    //NodeDict.ParallelLoop(async h =>
                    //{
                    //    if (h.Value.HasValue)
                    //    {
                    //        var blockList = await P2PClient.GetBlockList(h.Value.Value, h.Key);
                    //        if (blockList != null)
                    //        {
                    //            foreach (var block in blockList)
                    //            {
                    //                blockBag.Add((block, h.Key.NodeIP));
                    //            }
                    //        }
                    //    }
                    //    else
                    //    {
                    //        Console.WriteLine("No Value");
                    //    }
                    //});
                    var tasks = NodeDict.Select(async h =>
                    {
                        if (h.Value.HasValue)
                        {
                            var blockList = await P2PClient.GetBlockList(h.Value.Value, h.Key);
                            if (blockList != null)
                            {
                                foreach (var block in blockList)
                                {
                                    blockBag.Add((block, h.Key.NodeIP));
                                }
                            }
                        }
                        else
                        {
                            Console.WriteLine("No Value");
                        }
                    }).ToList();

                    await Task.WhenAll(tasks);

                    if (blockBag.Count > 0)
                    {
                        var blockBagOrdered = blockBag.OrderBy(x => x.Item1.Height);

                        // HAL-066 Fix: Add blocks to competing blocks list
                        foreach (var block in blockBagOrdered)
                        {
                            BlockStaging.Stage(block.Item1, block.Item2); // VX-19: de-duplicated staging
                        }

                        var stopwatch2 = new Stopwatch();
                        stopwatch2.Start();
                        stopwatch1.Stop();
                        Console.WriteLine($"Block Download time: {stopwatch1.ElapsedMilliseconds}");

                        await BlockValidatorService.ValidateBlocks();

                        stopwatch2.Stop();

                        
                        Console.WriteLine($"Block Processing time: {stopwatch2.ElapsedMilliseconds}");

                        _ = P2PClient.DropDisconnectedPeers();
                        var AvailableNode = Globals.Nodes.Values.Where(x => x.IsSendingBlock == 0).OrderByDescending(x => x.NodeHeight).FirstOrDefault();

                        if (AvailableNode != null)
                        {
                            var DownloadBuffer = BlockDict.AsParallel().Sum(x => x.Value.Sum(b => b.block.Size));
                            if (DownloadBuffer > MaxDownloadBuffer)
                            {
                                
                            }
                            else
                            {
                                
                            }
                        }

                        blockBag.Clear();
                    }
                }
            }
            catch(Exception ex)
            {
                if (Globals.PrintConsoleErrors == true)
                {
                    Console.WriteLine("Failure in GetAllBlocks Method");
                    Console.WriteLine(ex.ToString());
                }
            }
            finally 
            {
                try 
                { Globals.BlocksDownloadV2Slim.Release(); Globals.UseV2BlockDownload = false; } catch { }
                 
            }
        }
        /// <summary>
        /// STALL-RESOLVE: the download loops run "while peers are ahead". A node stranded on a
        /// dead fork with a live peer connected is ALWAYS behind, and every block it pulls fails
        /// PREVHASH validation, so the loop spun forever — and because every recovery path awaits
        /// the same download semaphore, recovery hung behind it indefinitely (IsRecoveryInProgress
        /// stuck true, fork detection never ran again). Two exits fix that:
        ///  1) a no-progress watchdog — tip unchanged for NO_PROGRESS_EXIT_SECONDS → leave the loop
        ///     (the height-check loops re-enter it every 10s anyway);
        ///  2) an explicit abort a recovery raises before it needs the semaphore.
        /// </summary>
        public const int NO_PROGRESS_EXIT_SECONDS = 90;
        private static volatile bool _abortRequested = false;

        /// <summary>
        /// DOWNLOAD-LOOP-FIX (Sep 2026): the inner task loop of <see cref="GetAllBlocks"/> re-arms
        /// itself — a block at tip+1 that downloads fine but is rejected by the validator is
        /// discarded from BlockDict and immediately re-queued, so the task dictionary never empties,
        /// the outer no-progress watchdog never runs, and the recovery that awaits this method hangs
        /// with IsRecoveryInProgress stuck (bootstrap node, block 7286401, 4h20m). After this many
        /// re-fetches of the same tip+1 height with no tip movement the loop exits.
        /// </summary>
        public const int MAX_TIP_REFETCHES_WITHOUT_PROGRESS = 25;

        /// <summary>
        /// How long the staged blocks may stay over <see cref="MaxDownloadBuffer"/> before the peer holding the lowest
        /// pending request is dropped and the run ends. Test seam.
        /// </summary>
        internal static long StaleBufferWaitSeconds = 30;

        /// <summary>Ask any running download loop to yield at its next iteration.</summary>
        public static void RequestAbort() => _abortRequested = true;

        /// <summary>True once the same tip+1 height has been re-fetched more than the cap allows.</summary>
        internal static bool ExceededTipRefetches(int refetches) => refetches > MAX_TIP_REFETCHES_WITHOUT_PROGRESS;

        /// <summary>
        /// The salt of <see cref="PeerOrderKey"/>, drawn once per run. Test seam.
        /// </summary>
        internal static byte[] PeerOrderSalt = System.Security.Cryptography.RandomNumberGenerator.GetBytes(16);

        /// <summary>
        /// Where a peer stands among others for this run: the same on every call, but drawn at random per node, so no
        /// peer can choose an address that puts it first or next.
        /// </summary>
        private static string PeerOrderKey(string? ip) =>
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(PeerOrderSalt.Concat(System.Text.Encoding.UTF8.GetBytes(ip ?? "")).ToArray()));

        /// <summary>
        /// The peer to ask for a block: among <paramref name="holders"/> (the peers that report its height), the highest
        /// whose height is no more than <paramref name="networkHeight"/> (<see cref="P2PClient.NetworkHeight"/>), so a
        /// peer that alone claims more is asked only for blocks no other peer has; <paramref name="usual"/> when none is.
        /// Peers at the same height are taken in <see cref="PeerOrderKey"/> order, and a peer whose last answer was slow
        /// (<see cref="AnsweredSlowly"/>) only when no other is.
        /// </summary>
        internal static NodeInfo CorroboratedSource(NodeInfo usual, IEnumerable<NodeInfo> holders, long networkHeight) =>
            holders.Where(n => n != null && n.NodeHeight <= networkHeight).OrderBy(AnsweredSlowly).ThenByDescending(n => n.NodeHeight)
                .ThenBy(n => PeerOrderKey(n.NodeIP), StringComparer.Ordinal).FirstOrDefault() ?? usual;

        /// <summary>
        /// Whether a peer's last answer to a block request took more than half the time allowed, within
        /// <see cref="NO_PROGRESS_EXIT_SECONDS"/> (<see cref="NodeInfo.SlowAnswerUntil"/>, set in P2PClient.GetBlock).
        /// </summary>
        internal static bool AnsweredSlowly(NodeInfo node) => node.SlowAnswerUntil > TimeUtil.GetTime();

        /// <summary>
        /// The peer to ask for the block at the tip's next height when it has already been asked for
        /// <paramref name="refetch"/> times in a row: <paramref name="usual"/> the first time (0); then, in
        /// <see cref="PeerOrderKey"/> order, each other holder (of <paramref name="holders"/>, those that report the
        /// height) whose height is no more than <paramref name="networkHeight"/>, then each holder that alone claims more,
        /// and round again. A peer whose copy keeps being refused is then not the only one asked, and a peer that alone
        /// claims more is asked only once every other holder has been, but is still asked: it may be the one honest peer.
        /// A holder whose last answer was slow (<see cref="AnsweredSlowly"/>) is moved past while any other is not.
        /// </summary>
        internal static NodeInfo TipRefetchSource(int refetch, NodeInfo usual, IEnumerable<NodeInfo> holders, long networkHeight)
        {
            var distinct = holders.Where(n => n != null).GroupBy(n => n.NodeIP).Select(g => g.First())
                .OrderBy(n => PeerOrderKey(n.NodeIP), StringComparer.Ordinal).ToList();
            if (refetch < 1 || distinct.Count == 0) return usual;
            var corroborated = distinct.Where(n => n.NodeHeight <= networkHeight).ToList();
            var from = Math.Max(usual == null ? -1 : corroborated.FindIndex(n => n.NodeIP == usual.NodeIP), 0);
            var inTurn = corroborated.Skip(from).Concat(corroborated.Take(from))
                .Concat(distinct.Where(n => n.NodeHeight > networkHeight)).ToList();
            var at = usual == null ? -1 : inTurn.FindIndex(n => n.NodeIP == usual.NodeIP);
            for (var step = 0; step < inTurn.Count; step++)
            {
                var next = inTurn[(int)((at + (long)refetch + step) % inTurn.Count)];
                if (!AnsweredSlowly(next)) return next;
            }
            return inTurn[(int)((at + (long)refetch) % inTurn.Count)];
        }

        private static bool ShouldExitLoop(ref long lastProgressHeight, ref long lastProgressTime, string loopName)
        {
            if (_abortRequested)
            {
                LogUtility.Log($"[{loopName}] download loop yielding: abort requested (recovery needs the download path).", "BlockDownloadService");
                return true;
            }
            var h = Globals.LastBlock.Height;
            var now = TimeUtil.GetTime();
            if (h != lastProgressHeight)
            {
                lastProgressHeight = h;
                lastProgressTime = now;
                return false;
            }
            if (now - lastProgressTime >= NO_PROGRESS_EXIT_SECONDS)
            {
                LogUtility.Log($"[{loopName}] download loop exiting: no progress past height {h} for {now - lastProgressTime}s while peers report {P2PClient.MaxHeight()} (likely a fork — stall resolution takes over).", "BlockDownloadService");
                return true;
            }
            return false;
        }

        public static async Task<bool> GetAllBlocks()
        {
            try
            {
                if (Globals.UseV2BlockDownload)
                {
                    await Task.Delay(1000);
                    return false;
                }
                await Globals.BlocksDownloadSlim.WaitAsync();
                _abortRequested = false;
                long lastProgressHeight = Globals.LastBlock.Height;
                long lastProgressTime = TimeUtil.GetTime();
                try
                {
                    while (Globals.LastBlock.Height < P2PClient.MaxHeight() || P2PClient.MaxHeight() == -1)
                    {
                        if (ShouldExitLoop(ref lastProgressHeight, ref lastProgressTime, "GetAllBlocks"))
                            break;

                        var coolDownTime = TimeUtil.GetTime();
                        var taskDict = new ConcurrentDictionary<long, (Task<Block> task, string ipAddress)>();
                        var heightToDownload = Globals.LastBlock.Height + 1;

                        // STALL-RESOLVE: while a fork recovery is in flight, only majority-verified
                        // sources are eligible and peers holding our losing hash are quarantined
                        // (see RecoverySourcePolicy). Outside recovery the policy is inert.
                        var tipHolders = Globals.Nodes.Values.Where(x => x.NodeHeight >= heightToDownload && x.IsConnected && RecoverySourcePolicy.IsEligible(x)).ToList();
                        var heightsFromNodes = tipHolders.GroupBy(x => x.NodeHeight)
                            .OrderBy(x => x.Key).Select((x, i) => (node: x.First(), height: heightToDownload + i))
                             .Where(x => x.node.NodeHeight >= x.height).ToArray();

                        if (!heightsFromNodes.Any())
                        {
                            await Task.Delay(20);
                            P2PClient.UpdateMaxHeight(Globals.Nodes.Values.Max(x => (long?)x.NodeHeight) ?? -1);
                            continue;
                        }
                        var tipHeight = heightToDownload;
                        heightToDownload += heightsFromNodes.Length;
                        heightsFromNodes.ParallelLoop(h =>
                        {
                            // The tip's next block goes to a peer whose height another peer also reports, as below.
                            var node = h.height == tipHeight
                                ? CorroboratedSource(h.node, tipHolders, P2PClient.NetworkHeight(Globals.Nodes.Values.Select(x => x.NodeHeight)))
                                : h.node;
                            taskDict[h.height] = (P2PClient.GetBlock(h.height, node), node.NodeIP);
                        });

                        var exitRequested = false;
                        // The tip's next block has just been asked for once.
                        long tipRefetchHeight = tipHeight;
                        var tipRefetches = 1;
                        var unanswered = 0;

                        while (taskDict.Any())
                        {
                            // DOWNLOAD-LOOP-FIX: the abort flag and the no-progress watchdog must be
                            // honoured here too — this loop re-arms itself when tip+1 keeps getting
                            // rejected, so the outer-loop check alone never runs.
                            if (ShouldExitLoop(ref lastProgressHeight, ref lastProgressTime, "GetAllBlocks"))
                            {
                                exitRequested = true;
                                break;
                            }
                            var completedTask = await Task.WhenAny(taskDict.Values.Select(x => x.task));
                            var result = await completedTask;

                            if (result == null)
                            {
                                var badTasks = taskDict.Where(x => x.Value.task.Id == completedTask.Id &&
                                    x.Value.task.IsCompleted).ToArray();

                                foreach (var badTask in badTasks)
                                {
                                    // Keep rotating sources, but no block came back for validation to reject.
                                    if (badTask.Key == tipRefetchHeight) unanswered++;
                                    taskDict.TryRemove(badTask.Key, out _);
                                }

                                heightToDownload = Math.Min(heightToDownload, badTasks.Min(x => x.Key));
                            }
                            else
                            {
                                var resultHeight = result.Height;
                                var (_, ipAddress) = taskDict[resultHeight];
                                
                                // HAL-066 Fix: Add block to competing blocks list
                                BlockStaging.Stage(result, ipAddress); // VX-19: de-duplicated staging
                                
                                taskDict.TryRemove(resultHeight, out _);
                                _ = BlockValidatorService.ValidateBlocks(true);
                            }

                            _ = P2PClient.DropDisconnectedPeers();
                            var AvailableNode = Globals.Nodes.Values.Where(x => x.IsSendingBlock == 0 && RecoverySourcePolicy.IsEligible(x)).OrderByDescending(x => x.NodeHeight).FirstOrDefault();
                            if (AvailableNode != null)
                            {
                                var DownloadBuffer = BlockStaging.StagedBytes();
                                if (DownloadBuffer > MaxDownloadBuffer)
                                {
                                    if (TimeUtil.GetTime() - coolDownTime > StaleBufferWaitSeconds && taskDict.Keys.Any())
                                    {
                                        var staleHeight = taskDict.Keys.Min();
                                        var staleTask = taskDict[staleHeight];
                                        if (Globals.Nodes.TryRemove(staleTask.ipAddress, out var staleNode) && staleNode.Connection != null)
                                            _ = staleNode.Connection.DisposeAsync();
                                        taskDict.TryRemove(staleHeight, out _);
                                        // One such drop ends this run, as it always did (disposing the running task here
                                        // threw): it is never repeated within a run.
                                        exitRequested = true;
                                        break;
                                    }
                                }
                                else
                                {
                                    var nextHeightToValidate = Globals.LastBlock.Height + 1;
                                    if (!BlockDict.ContainsKey(nextHeightToValidate) && !taskDict.ContainsKey(nextHeightToValidate))
                                        heightToDownload = nextHeightToValidate;
                                    while (taskDict.ContainsKey(heightToDownload))
                                        heightToDownload++;
                                    if (heightToDownload > P2PClient.MaxHeight())
                                        continue;

                                    // DOWNLOAD-LOOP-FIX: count re-fetches of the same tip+1 height. A block
                                    // that downloads but is rejected every time is not a download problem —
                                    // bail so the caller (fork recovery, height-check loop) can act on it.
                                    if (heightToDownload == nextHeightToValidate)
                                    {
                                        if (heightToDownload == tipRefetchHeight)
                                            tipRefetches++;
                                        else
                                        {
                                            tipRefetchHeight = heightToDownload;
                                            tipRefetches = 1;
                                            unanswered = 0;
                                        }

                                        if (ExceededTipRefetches(tipRefetches - unanswered))
                                        {
                                            LogUtility.Log(
                                                $"[GetAllBlocks] download loop exiting: block {heightToDownload} was fetched {tipRefetches - unanswered} times " +
                                                $"without the tip advancing past {Globals.LastBlock.Height} — it is being rejected by validation, not failing to download.",
                                                "BlockDownloadService");
                                            exitRequested = true;
                                            break;
                                        }
                                    }

                                    // The block goes to a peer whose height another peer also reports, not to one
                                    // that alone claims more, when such a peer has it. A peer that served this block
                                    // without the record it carries is asked again only when no other peer has it.
                                    // Asked again, the block goes to each such peer that has it in turn, then to the others.
                                    var holders = Globals.Nodes.Values.Where(x =>
                                        x.IsSendingBlock == 0 && x.IsConnected && x.NodeHeight >= heightToDownload && RecoverySourcePolicy.IsEligible(x)).ToList();
                                    var networkHeight = P2PClient.NetworkHeight(Globals.Nodes.Values.Select(x => x.NodeHeight));
                                    var source = CorroboratedSource(AvailableNode, holders, networkHeight);
                                    if (heightToDownload == nextHeightToValidate)
                                        source = CarriedRecordCompletion.PreferSource(heightToDownload,
                                            TipRefetchSource(tipRefetches - 1, source, holders, networkHeight), holders);
                                    taskDict[heightToDownload] = (P2PClient.GetBlock(heightToDownload, source),
                                        source.NodeIP);
                                }
                            }
                        }

                        if (exitRequested)
                            break;
                    }
                }
                catch (Exception ex)
                {
                    //Error
                    if (Globals.PrintConsoleErrors == true)
                    {
                        Console.WriteLine("Failure in GetAllBlocks Method");
                        Console.WriteLine(ex.ToString());
                    }
                }
            }
            catch { }
            finally
            {
                try { Globals.BlocksDownloadSlim.Release(); } catch { }
            }
                        
            return false;
        }

        /// <summary>
        /// HAL-066 Fix: Resolve block collisions using deterministic fork-choice rule
        /// </summary>
        public static async Task<Block?> BlockCollisionResolve(Block block1, Block block2)
        {
            if (block1.Height != block2.Height)
            {
                ErrorLogUtility.LogError(
                    $"BlockCollisionResolve called with blocks at different heights: {block1.Height} vs {block2.Height}",
                    "BlockDownloadService.BlockCollisionResolve()");
                return null;
            }
            
            if (block1.Hash == block2.Hash)
                return block1; // Same block
            
            // Fork-choice rule: Lowest hash wins (deterministic across all nodes)
            var winner = string.Compare(block1.Hash, block2.Hash, StringComparison.Ordinal) < 0 
                ? block1 
                : block2;
            
            if (Globals.OptionalLogging)
            {
                ErrorLogUtility.LogError(
                    $"HAL-066: Fork resolved at height {block1.Height}. " +
                    $"Selected: {winner.Hash}, Rejected: {(winner == block1 ? block2.Hash : block1.Hash)}",
                    "BlockDownloadService.BlockCollisionResolve()");
            }
            
            return winner;
        }

    }
}
