using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.P2P;
using VerifiedXCore.Utilities;
using System.Collections.Concurrent;

namespace VerifiedXCore.Services
{
    public class MempoolBroadcastService
    {
        static SemaphoreSlim MempoolBroadcastServiceLock = new SemaphoreSlim(1, 1);
        private static ConcurrentDictionary<string, int> RebroadcastDict = new ConcurrentDictionary<string, int>();
        /// <summary>
        /// The waiting transactions this pass sends out: those 20 seconds old or more, and again those two minutes old or
        /// more, leaving out any its peers refuse for its age. An attestation transaction is admitted only within
        /// <see cref="BtcAttestTxValidator.MaxAgeAtAdmissionSeconds"/> of its timestamp, so every re-send of one past that
        /// was refused by each peer it reached. It stays in this node's pool as before.
        /// </summary>
        internal static (List<Transaction> First, List<Transaction> Again) ToSend(IEnumerable<Transaction> pool, long nowUnix)
        {
            var sendable = pool.Where(x => !BtcAttestTxValidator.TooOldForPeers(x, nowUnix)).ToList();
            return (sendable.Where(x => x.Timestamp <= nowUnix - 20).ToList(), sendable.Where(x => x.Timestamp <= nowUnix - 120).ToList());
        }

        public static async Task Run()
        {
            while(true)
            {
                var delay = Task.Delay(5000); // Changed from 1000ms to 5000ms to reduce broadcast frequency
                if (Globals.StopAllTimers && !Globals.IsChainSynced)
                {
                    await delay;
                    continue;
                }

                await MempoolBroadcastServiceLock.WaitAsync();

                try
                {
                    await StartupService.ClearStaleMempool();

                    var mempoolList = TransactionData.GetMempool();
                    if (mempoolList != null)
                    {
                        var (mempool, rebroadcastMempool) = ToSend(mempoolList, TimeUtil.GetTime());
                        if (mempool.Count() > 0)
                        {
                            foreach (var mempoolEntry in mempool)
                            {
                                if (RebroadcastDict.TryGetValue(mempoolEntry.Hash, out var rebr))
                                {
                                    if (rebr < 3)
                                    {
                                        RebroadcastDict[mempoolEntry.Hash] += 1;
                                        
                                        // Update last broadcast time before rebroadcasting
                                        Globals.TxLastBroadcastTime[mempoolEntry.Hash] = TimeUtil.GetTime();

                                        await P2PClient.SendTXMempool(mempoolEntry);//send out to mempool
                                        
                                    }
                                }
                                else
                                {
                                    RebroadcastDict.TryAdd(mempoolEntry.Hash, 1);
                                    
                                    // Update last broadcast time before rebroadcasting
                                    Globals.TxLastBroadcastTime[mempoolEntry.Hash] = TimeUtil.GetTime();
   
                                    await P2PClient.SendTXMempool(mempoolEntry);//send out to mempool

                                }

                                await Task.Delay(100); // Slight delay to prevent network flooding;
                            }
                        }

                        //rebroadcast
                        if (rebroadcastMempool.Count() > 0)
                        {
                            foreach (var mempoolEntry in rebroadcastMempool)
                            {
                                if (RebroadcastDict.TryGetValue(mempoolEntry.Hash, out var rebr))
                                {
                                    if (rebr <= 6)
                                    {
                                        RebroadcastDict[mempoolEntry.Hash] += 1;

                                        // Update last broadcast time before rebroadcasting
                                        Globals.TxLastBroadcastTime[mempoolEntry.Hash] = TimeUtil.GetTime();

                                        await P2PClient.SendTXMempool(mempoolEntry);//send out to mempool

                                    }
                                }
                                else
                                {
                                    RebroadcastDict.TryAdd(mempoolEntry.Hash, 1);

                                    // Update last broadcast time before rebroadcasting
                                    Globals.TxLastBroadcastTime[mempoolEntry.Hash] = TimeUtil.GetTime();

                                    await P2PClient.SendTXMempool(mempoolEntry);//send out to mempool

                                }

                                await Task.Delay(100); // Slight delay to prevent network flooding;
                            }
                        }
                    }
                }
                finally
                {
                    MempoolBroadcastServiceLock.Release();
                    
                    //clear old cache
                    var rebroadcastList = RebroadcastDict.Keys.ToList();
                    if(rebroadcastList.Any())
                    {
                        var mempoolList = TransactionData.GetMempool();
                        if(mempoolList != null)
                        {
                            foreach(var hash in rebroadcastList)
                            {
                                try
                                {
                                    var mempoolTx = mempoolList.Where(x => x.Hash == hash).FirstOrDefault();
                                    if (mempoolTx == null)
                                    {
                                        RebroadcastDict.TryRemove(hash, out _);
                                    }
                                }
                                catch
                                { }
                            }
                        }
                    }
                    
                    // Cleanup TxLastBroadcastTime for TXs no longer in mempool or very old
                    var broadcastList = Globals.TxLastBroadcastTime.Keys.ToList();
                    if(broadcastList.Any())
                    {
                        var mempoolList = TransactionData.GetMempool();
                        var currentTime = TimeUtil.GetTime();
                        
                        foreach(var hash in broadcastList)
                        {
                            try
                            {
                                // Remove if no longer in mempool
                                if(mempoolList != null)
                                {
                                    var mempoolTx = mempoolList.Where(x => x.Hash == hash).FirstOrDefault();
                                    if (mempoolTx == null)
                                    {
                                        Globals.TxLastBroadcastTime.TryRemove(hash, out _);
                                        continue;
                                    }
                                }
                                
                                // Remove if older than 10 minutes (600 seconds)
                                if (Globals.TxLastBroadcastTime.TryGetValue(hash, out var lastTime))
                                {
                                    if (currentTime - lastTime > 600)
                                    {
                                        Globals.TxLastBroadcastTime.TryRemove(hash, out _);
                                    }
                                }
                            }
                            catch
                            { }
                        }
                    }
                }

                await delay;
            }   
        }
    }
}
