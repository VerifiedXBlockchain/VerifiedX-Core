using Newtonsoft.Json;
using VerifiedXCore.Models;
using VerifiedXCore.Privacy;
using VerifiedXCore.Utilities;
using VerifiedXCore.P2P;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using VerifiedXCore.Services;
using System.Numerics;
using VerifiedXCore.EllipticCurve;
using System.Globalization;
using VerifiedXCore.Extensions;
using System.Security.Principal;
using LiteDB;

namespace VerifiedXCore.Data
{
    internal class BlockchainData
    {
        public IList<Transaction> PendingTransactions = new List<Transaction>();
        public Blockchain Chain { get; set; }
        public static string ChainRef { get; set; }

        public static int BlockVersion { get; set; }
        static SemaphoreSlim BlockAddLock = new SemaphoreSlim(1, 1);

        #region Initialize Chain
        internal static async Task InitializeChain(IReadOnlyDictionary<string, decimal>? balances = null)
        {
            if (BlockData.GetBlocks().FindOne(x => true) != null) return;

            // The balance sheet is the whole first block. Pool admission and sender limits apply only to later transactions.
            balances ??= GenesisBalanceUtility.GenesisBalances();
            var block = BlockData.CreateGenesisBlock(TransactionData.GenesisPayments(balances).ToList());
            GenesisRules.RequireBalances(block, balances);
            await StoreBlock(block, notifyCLI: false, createGenesis: true);
            await TransactionData.GetPool().DeleteAllSafeAsync();
        }

        #endregion

        #region Craft Block V2 and V3
        public static async Task<Block?> CraftNewBlock_New(string validator, int totalVals, string valAnswer)
        {
            try
            {
                Block block;
                int craftCount = 1;
                bool blockCrafted = false;
                do
                {
                    await BlockValidatorService.ValidationDelay();

                    var startCraftTimer = DateTime.UtcNow;
                    var validatorAccount = AccountData.GetSingleAccount(validator);

                    if (validatorAccount == null)
                    {
                        return null;
                    }

                    var lastBlock = Globals.LastBlock;
                    var height = lastBlock.Height + 1;

                    //Need to get master node validator.
                    var timestamp = TimeUtil.GetTime();

                    if (timestamp <= Globals.LastBlock.Timestamp)
                        timestamp = Globals.LastBlock.Timestamp + 1;

                    //Get tx's from Mempool. The block's time is fixed first: the transactions are chosen with contract
                    //code read as of the block they will be in, as every node will read it when it judges the block.
                    List<Transaction> processedTxPool;
                    using (VerifiedXCore.Services.ContractClock.ForBlock(timestamp, height))
                        processedTxPool = await TransactionData.ProcessTxPool();
                    var txPool = TransactionData.GetPool();

                    var transactionList = new List<Transaction>();

                    var coinbase_tx2 = new Transaction
                    {
                        Amount = GetBlockReward(),
                        ToAddress = validator,
                        Fee = 0.00M,
                        Timestamp = timestamp,
                        FromAddress = "Coinbase_BlkRwd",
                        TransactionType = TransactionType.TX
                    };

                    if (processedTxPool.Count() > 0)
                    {
                        //commenting these out to test burning of fee.
                        //coinbase_tx.Amount = GetTotalFees(processedTxPool);
                        //coinbase_tx.Build();
                        coinbase_tx2.Build();

                        //transactionList.Add(coinbase_tx);
                        transactionList.Add(coinbase_tx2);

                        transactionList.AddRange(LedgerIntegrityRules.WithinContractReadBudget(LedgerIntegrityRules.WithinTransactionCap(PrivateTransactionTypes.TakeWhilePrivateTxCap(processedTxPool), transactionList.Count, height), height, timestamp));

                        //need to only delete processed mempool tx's in event new ones get added while creating block.
                        //delete after block is added, so they can't  be re-added before block is over.
                        foreach (var tx in processedTxPool)
                        {
                            var txRec = txPool.FindOne(x => x.Hash == tx.Hash);
                            if (txRec != null)
                            {
                                //txPool.DeleteManySafe(x => x.Hash == tx.Hash);
                            }
                        }
                    }
                    else
                    {
                        coinbase_tx2.Build();
                        transactionList.Add(coinbase_tx2);
                    }

                    block = new Block
                    {
                        Height = height,
                        Timestamp = timestamp,
                        Transactions = GiveOtherInfos(transactionList, height),
                        Validator = validator,
                        ChainRefId = ChainRef,
                        TotalValidators = totalVals,
                        ValidatorAnswer = valAnswer
                    };
                    block.Build();

                    //Add validator signature
                    block.ValidatorSignature = SignatureService.ValidatorSignature(block.Hash);

                    //block size
                    var str = JsonConvert.SerializeObject(block);
                    block.Size = str.Length;

                    // get craft time    
                    var endTimer = DateTime.UtcNow;
                    var buildTime = endTimer - startCraftTimer;
                    block.BCraftTime = buildTime.Milliseconds;

                
                    blockCrafted = await BlockValidatorService.ValidateBlockForTask(block, true);
                    if (blockCrafted == true)
                    {
                        break;
                    }
                    else
                    {
                        craftCount += 1; //add count to attempts and retry.
                    }

                } while (craftCount != 5); // this will try up to 5 times to craft a block

                if (blockCrafted == true)
                {
                    return block;
                }


            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError(ex.ToString(), "BlockchainData.CraftNewBlock(string validator)");
            }
            // start craft time
            return null;
        }

        #endregion

        #region Craft Block V4
        public static async Task<Block?> CraftBlock_V4(string validator, int totalVals, string valAnswer, long height)
        {
            try
            {
                Block block;
                int craftCount = 1;
                bool blockCrafted = false;
                do
                {
                    await BlockValidatorService.ValidationDelay();

                    var startCraftTimer = DateTime.UtcNow;
                    var validatorAccount = AccountData.GetSingleAccount(validator);

                    if (validatorAccount == null)
                    {
                        return null;
                    }

                    //Need to get master node validator.
                    var timestamp = TimeUtil.GetTime();

                    if (timestamp <= Globals.LastBlock.Timestamp)
                        timestamp = Globals.LastBlock.Timestamp + 1;

                    //Get tx's from Mempool. The block's time is fixed first: the transactions are chosen with contract
                    //code read as of the block they will be in, as every node will read it when it judges the block.
                    List<Transaction> processedTxPool;
                    using (VerifiedXCore.Services.ContractClock.ForBlock(timestamp, Globals.LastBlock.Height + 1))
                        processedTxPool = await TransactionData.ProcessTxPool();
                    var txPool = TransactionData.GetPool();

                    var transactionList = new List<Transaction>();

                    var coinbase_tx2 = new Transaction
                    {
                        Amount = GetBlockReward(),
                        ToAddress = validator,
                        Fee = 0.00M,
                        Timestamp = timestamp,
                        FromAddress = "Coinbase_BlkRwd",
                        TransactionType = TransactionType.TX
                    };

                    if (processedTxPool.Count() > 0)
                    {
                        //commenting these out to test burning of fee.
                        //coinbase_tx.Amount = GetTotalFees(processedTxPool);
                        //coinbase_tx.Build();
                        coinbase_tx2.Build();

                        //transactionList.Add(coinbase_tx);
                        transactionList.Add(coinbase_tx2);

                        transactionList.AddRange(LedgerIntegrityRules.WithinContractReadBudget(LedgerIntegrityRules.WithinTransactionCap(PrivateTransactionTypes.TakeWhilePrivateTxCap(processedTxPool), transactionList.Count, height), height, timestamp));

                        //need to only delete processed mempool tx's in event new ones get added while creating block.
                        //delete after block is added, so they can't  be re-added before block is over.
                        foreach (var tx in processedTxPool)
                        {
                            var txRec = txPool.FindOne(x => x.Hash == tx.Hash);
                            if (txRec != null)
                            {
                                //txPool.DeleteManySafe(x => x.Hash == tx.Hash);
                            }
                        }
                    }
                    else
                    {
                        coinbase_tx2.Build();
                        transactionList.Add(coinbase_tx2);
                    }

                    block = new Block
                    {
                        Height = height,
                        Timestamp = timestamp,
                        Transactions = GiveOtherInfos(transactionList, height),
                        Validator = validator,
                        ChainRefId = ChainRef,
                        TotalValidators = totalVals,
                        ValidatorAnswer = valAnswer
                    };
                    block.Build();

                    if(block.PrevHash == "0")
                    {
                        if(Globals.OptionalLogging)
                            ErrorLogUtility.LogError("Block Previous Hash not available.", "BlockchainData.CraftBlock_V4()");

                        return null;
                    }    

                    //Add validator signature
                    block.ValidatorSignature = SignatureService.ValidatorSignature(block.Hash);

                    //block size
                    var str = JsonConvert.SerializeObject(block);
                    block.Size = str.Length;

                    // get craft time    
                    var endTimer = DateTime.UtcNow;
                    var buildTime = endTimer - startCraftTimer;
                    block.BCraftTime = buildTime.Milliseconds;


                    blockCrafted = await BlockValidatorService.ValidateBlock(block, true, false, true);
                    if (blockCrafted == true)
                    {
                        break;
                    }
                    else
                    {
                        craftCount += 1; //add count to attempts and retry.
                    }

                } while (craftCount != 5); // this will try up to 5 times to craft a block

                if (blockCrafted == true)
                {
                    return block;
                }


            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError(ex.ToString(), "BlockchainData.CraftBlock_V4()");
            }
            // start craft time
            return null;
        }
        #endregion

        #region Craft Block V5
        public static async Task<Block?> CraftBlock_V5(string validator, int totalVals, string valAnswer, long height, bool skipTXs = false, bool validateOnly = false)
        {
            try
            {
                Block block;
                int craftCount = 1;
                bool blockCrafted = false;
                do
                {
                    await BlockValidatorService.ValidationDelay();

                    var startCraftTimer = DateTime.UtcNow;
                    var validatorAccount = AccountData.GetSingleAccount(validator);

                    if (validatorAccount == null)
                    {
                        return null;
                    }

                    if(height == Globals.SpecialBlockHeight)
                    {
                        var specialBlock = await CraftSpecialBlock(validator, totalVals, valAnswer, height, skipTXs);
                        if(specialBlock != null)
                            return specialBlock;
                    }

                    //Need to get master node validator.
                    var timestamp = TimeUtil.GetTime();

                    if (timestamp <= Globals.LastBlock.Timestamp)
                        timestamp = Globals.LastBlock.Timestamp + 1;

                    //Get tx's from Mempool. The block's time is fixed first: the transactions are chosen with contract
                    //code read as of the block they will be in, as every node will read it when it judges the block.
                    //The code is read once for that, for the choice below and for this node's own check of the block.
                    using var craftReads = VerifiedXCore.Trillium.CraftReads.Open();
                    List<Transaction> processedTxPool;
                    using (VerifiedXCore.Services.ContractClock.ForBlock(timestamp, Globals.LastBlock.Height + 1))
                        processedTxPool = await TransactionData.ProcessTxPool();
                    var txPool = TransactionData.GetPool();

                    var transactionList = new List<Transaction>();

                    var coinbase_tx2 = new Transaction
                    {
                        Amount = 0.00M,
                        ToAddress = validator,
                        Fee = 0.00M,
                        Timestamp = timestamp,
                        FromAddress = "Coinbase_BlkRwd",
                        TransactionType = TransactionType.TX
                    };

                    if (processedTxPool.Count() > 0)
                    {
                        //commenting these out to test burning of fee.
                        //coinbase_tx.Amount = GetTotalFees(processedTxPool);
                        //coinbase_tx.Build();
                        coinbase_tx2.Build();

                        //transactionList.Add(coinbase_tx);
                        transactionList.Add(coinbase_tx2);

                        //We will skip during proof generation
                        if(!skipTXs)
                            transactionList.AddRange(LedgerIntegrityRules.WithinContractReadBudget(LedgerIntegrityRules.WithinTransactionCap(PrivateTransactionTypes.TakeWhilePrivateTxCap(processedTxPool), transactionList.Count, height), height, timestamp));
                    }
                    else
                    {
                        coinbase_tx2.Build();
                        transactionList.Add(coinbase_tx2);
                    }

                    block = new Block
                    {
                        Height = height,
                        Timestamp = timestamp,
                        Transactions = GiveOtherInfos(transactionList, height),
                        Validator = validator,
                        ChainRefId = ChainRef,
                        TotalValidators = totalVals,
                        ValidatorAnswer = valAnswer
                    };
                    // From the VRF height: the producer's proof over its height's seed and the chain's mix, both hashed.
                    var vrfKey = KeyParsing.SigningKeyBytesFromStored(AccountData.GetSingleAccount(Globals.ValidatorAddress)?.GetKey);
                    if (!BlockVrf.Attach(block, Globals.LastBlock, vrfKey == null ? "" : Convert.ToHexString(vrfKey)))
                    {
                        ErrorLogUtility.LogError("No VRF proof could be made for this block: its seed or the previous block's mix is not known.", "BlockchainData.CraftBlock_V5()");
                        return null;
                    }
                    // From the membership chain height: the records this node holds that the chain has not carried yet.
                    Services.MembershipChain.AttachPending(block);
                    block.Build();

                    if (block.PrevHash == "0")
                    {
                        if (Globals.OptionalLogging)
                            ErrorLogUtility.LogError("Block Previous Hash not available.", "BlockchainData.CraftBlock_V5()");

                        return null;
                    }

                    //Add validator signature
                    block.ValidatorSignature = SignatureService.ValidatorSignature(block.Hash);

                    //block size
                    var str = JsonConvert.SerializeObject(block);
                    block.Size = str.Length;

                    // get craft time    
                    var endTimer = DateTime.UtcNow;
                    var buildTime = endTimer - startCraftTimer;
                    block.BCraftTime = buildTime.Milliseconds;


                    blockCrafted = await BlockValidatorService.ValidateBlock(block, true, false, validateOnly, true);
                    if (blockCrafted == true)
                    {
                        break;
                    }
                    else
                    {
                        craftCount += 1; //add count to attempts and retry.
                    }

                } while (craftCount != 5);

                if (blockCrafted == true)
                {
                    return block;
                }
            }
            catch(Exception ex)
            {
                ErrorLogUtility.LogError(ex.ToString(), "BlockchainData.CraftBlock_V5()");
            }

            return null;
        }

        private static async Task<Block?> CraftSpecialBlock(string validator, int totalVals, string valAnswer, long height, bool skipTXs = false)
        {
            Block block;
            int craftCount = 1;
            bool blockCrafted = false;
            try
            {
                do
                {
                    await BlockValidatorService.ValidationDelay();

                    var startCraftTimer = DateTime.UtcNow;
                    var validatorAccount = AccountData.GetSingleAccount(validator);

                    if (validatorAccount == null)
                    {
                        return null;
                    }

                    //Need to get master node validator.
                    var timestamp = TimeUtil.GetTime();

                    if (timestamp <= Globals.LastBlock.Timestamp)
                        timestamp = Globals.LastBlock.Timestamp + 1;

                    var postMineBalance = 200_000_000M - AccountStateTrei.GetNetworkTotal();

                    var transactionList = new List<Transaction>();

                    var coinbase_tx2 = new Transaction
                    {
                        Amount = 0.00M,
                        ToAddress = validator,
                        Fee = 0.00M,
                        Timestamp = timestamp,
                        FromAddress = "Coinbase_BlkRwd",
                        TransactionType = TransactionType.TX
                    };

                    var coinbase_special = new Transaction
                    {
                        Amount = postMineBalance,
                        ToAddress = Globals.GenesisValidator,
                        Fee = 0.00M,
                        Timestamp = timestamp,
                        FromAddress = "Coinbase_BlkRwd",
                        TransactionType = TransactionType.TX
                    };


                    coinbase_tx2.Build();
                    coinbase_special.Build();

                    transactionList.Add(coinbase_tx2);
                    transactionList.Add(coinbase_special);

                    block = new Block
                    {
                        Height = height,
                        Timestamp = timestamp,
                        Transactions = GiveOtherInfos(transactionList, height),
                        Validator = validator,
                        ChainRefId = ChainRef,
                        TotalValidators = totalVals,
                        ValidatorAnswer = valAnswer
                    };
                    // From the VRF height: the producer's proof over its height's seed and the chain's mix, both hashed.
                    var vrfKey = KeyParsing.SigningKeyBytesFromStored(AccountData.GetSingleAccount(Globals.ValidatorAddress)?.GetKey);
                    if (!BlockVrf.Attach(block, Globals.LastBlock, vrfKey == null ? "" : Convert.ToHexString(vrfKey)))
                    {
                        ErrorLogUtility.LogError("No VRF proof could be made for this block: its seed or the previous block's mix is not known.", "BlockchainData.CraftBlock_V5()");
                        return null;
                    }
                    // From the membership chain height: the records this node holds that the chain has not carried yet.
                    Services.MembershipChain.AttachPending(block);
                    block.Build();

                    if (block.PrevHash == "0")
                    {
                        if (Globals.OptionalLogging)
                            ErrorLogUtility.LogError("Block Previous Hash not available.", "BlockchainData.CraftBlock_V5()");

                        return null;
                    }

                    //Add validator signature
                    block.ValidatorSignature = SignatureService.ValidatorSignature(block.Hash);

                    //block size
                    var str = JsonConvert.SerializeObject(block);
                    block.Size = str.Length;

                    // get craft time    
                    var endTimer = DateTime.UtcNow;
                    var buildTime = endTimer - startCraftTimer;
                    block.BCraftTime = buildTime.Milliseconds;


                    blockCrafted = await BlockValidatorService.ValidateBlock(block, true, false, true, true);
                    if (blockCrafted == true)
                    {
                        break;
                    }
                    else
                    {
                        craftCount += 1; //add count to attempts and retry.
                    }

                } while (craftCount != 5);

                if (blockCrafted == true)
                {
                    return block;
                }
            }
            catch (Exception ex)
            {
            }

            return null;
        }

        #endregion

        public static decimal GetBlockReward()
        {
            var BlockReward = HalvingUtility.GetBlockReward();
            return BlockReward;
        }
        public static List<Transaction> GiveOtherInfos(List<Transaction> trxs, long height)
        {
            foreach (var trx in trxs)
            {
                trx.Height = height;
                Block.SetFieldsOutsideTheRoot(height, trx);
            }
            return trxs;
        }

        public static LiteDB.ILiteCollection<Block> GetBlocks()
        {
            try
            {
                var blocks = DbContext.DB.GetCollection<Block>(DbContext.RSRV_BLOCKS);
                return blocks;
            }
            catch(Exception ex)
            {                
                ErrorLogUtility.LogError(ex.ToString(), "BlockchainData.GetBlocks()");
                return null;
            }
            
        }
        public static Block GetGenesisBlock()
        {
            var block = GetBlocks().FindOne(x => true);
            return block;
        }
        private static long _wholeBlockReads;
        /// <summary>Tests only: how many whole blocks were read by height (<see cref="GetBlockByHeight"/>).</summary>
        internal static long WholeBlockReadsForTests => System.Threading.Interlocked.Read(ref _wholeBlockReads);

        /// <summary>
        /// The hash of this node's block at <paramref name="height"/>, or null when it holds none: read without the block's transactions, so it costs the same for a full block as for an empty one.
        /// One that cannot be read (a stored block whose hash is no text, or is missing) is a fault of this node, thrown as one: no answer about what a transaction says of that block.
        /// </summary>
        public static string? GetBlockHashByHeight(long height) => NodeStateFaultException.OnRead($"The hash of block {height}", () =>
        {
            var held = GetBlocks().Query().Where(x => x.Height == height).Select(x => x.Hash).Limit(1).ToList();
            if (held.Count == 0) return null;
            return string.IsNullOrEmpty(held[0]) ? throw new InvalidDataException("the stored block has none") : held[0];
        });

        /// <summary>
        /// The hash of this node's block at <paramref name="height"/> as its stored row gives it, empty or missing as it is, or null when it
        /// holds none: what <c>GetBlockByHeight(height)?.Hash</c> gives, read without the block's transactions when the stored hash is text
        /// or missing. A stored hash of any other kind is read with the whole block, what that throws included. For a look-up that keys a
        /// cache on the hash and, when there is none, reads the blocks itself.
        /// </summary>
        internal static string? StoredBlockHashAt(long height)
        {
            var held = DbContext.DB.GetCollection(DbContext.RSRV_BLOCKS).Query().Where(DbQuery.EQ("Height", height)).Select("{ h: $.Hash }").Limit(1).ToList();
            if (held.Count == 0) return null;
            var hash = held[0]["h"];
            if (hash.IsNull) return null;
            return hash.IsString ? hash.AsString : GetBlockByHeight(height)?.Hash;
        }

        /// <summary>
        /// The time of this node's block at <paramref name="height"/>, or null when it holds none: what <c>GetBlockByHeight(height)?.Timestamp</c>
        /// gives, read as <see cref="StoredBlockHashAt"/> reads the hash. A stored time that is missing or of another kind is read with the whole block.
        /// </summary>
        internal static long? StoredBlockTimeAt(long height)
        {
            var held = DbContext.DB.GetCollection(DbContext.RSRV_BLOCKS).Query().Where(DbQuery.EQ("Height", height)).Select("{ t: $.Timestamp }").Limit(1).ToList();
            if (held.Count == 0) return null;
            var time = held[0]["t"];
            return time.IsInt64 ? time.AsInt64 : GetBlockByHeight(height)?.Timestamp;
        }

        /// <summary>
        /// The hash of the election record this node's block at <paramref name="height"/> carries, or null when it holds none or the block carries
        /// none: what <c>GetBlockByHeight(height)?.MembershipRecord?.RecordHash</c> gives, read as <see cref="StoredBlockHashAt"/> reads the block's own.
        /// </summary>
        internal static string? StoredElectionHashAt(long height)
        {
            var held = DbContext.DB.GetCollection(DbContext.RSRV_BLOCKS).Query().Where(DbQuery.EQ("Height", height)).Select("{ r: $.MembershipRecord.RecordHash }").Limit(1).ToList();
            if (held.Count == 0 || held[0]["r"].IsNull) return null;
            return held[0]["r"].IsString ? held[0]["r"].AsString : GetBlockByHeight(height)?.MembershipRecord?.RecordHash;
        }

        /// <summary>A stored block's fields, all but its transactions.</summary>
        private static readonly string AllButTheTransactions = "{ " + string.Join(", ", typeof(Block).GetProperties()
            .Where(p => p.CanWrite && p.Name != nameof(Block.Transactions)).Select(p => $"{p.Name}: $.{p.Name}")) + " }";

        /// <summary>
        /// This node's block at <paramref name="height"/> without its transactions (<see cref="Block.Transactions"/> is null), or null when it holds
        /// none: in all else what <see cref="GetBlockByHeight"/> gives. For whoever uses a block's header, its certificate or the committee records it carries.
        /// </summary>
        internal static Block? StoredBlockWithoutTransactionsAt(long height)
        {
            var held = DbContext.DB.GetCollection(DbContext.RSRV_BLOCKS).Query().Where(DbQuery.EQ("Height", height)).Select(AllButTheTransactions).Limit(1).ToList();
            if (held.Count == 0) return null;
            foreach (var missing in held[0].Where(f => f.Value.IsNull).Select(f => f.Key).ToList()) held[0].Remove(missing); // a field the row has not is asked for all the same
            return DbContext.DB.Mapper.ToObject<Block>(held[0]);
        }

        /// <summary>The VRF mix of this node's block at <paramref name="height"/> (BlockVrf), or null when it holds none or the block has none: read as <see cref="GetBlockHashByHeight"/> reads the hash.</summary>
        public static string? GetBlockVrfMixByHeight(long height) => NodeStateFaultException.OnRead($"The VRF mix of block {height}", () =>
            GetBlocks().Query().Where(x => x.Height == height).Select(x => x.VrfMix).Limit(1).ToList().FirstOrDefault());

        public static Block? GetBlockByHeight(long height)
        {
            System.Threading.Interlocked.Increment(ref _wholeBlockReads);
            var blocks = GetBlocks();
            var block = blocks.Query().Where(x => x.Height == height).FirstOrDefault();
            return block;
        }

        /// <summary>
        /// The time of the block before Globals.PathAuditRulesHeight or of the block at it, for the rules that measure from
        /// the start of the path-audit rules, as judged at <paramref name="judgedAt"/>: this node's copy of the block, or, when
        /// the height judged is past it and this node does not hold it, the time this network's chain has for it
        /// (Globals.PathAuditRulesPriorBlockTime). A node started from a copy without those blocks judged a vault's creation
        /// and a reserve row's settlement without them. Null when the chain has not reached the block.
        /// </summary>
        public static long? PathAuditRulesBlockTime(long height, long judgedAt)
        {
            if (StoredBlockTimeAt(height) is { } held) return held;
            if (judgedAt <= height || Globals.PathAuditRulesHeight != Globals.PathAuditRulesTimesHeight) return null;
            if (height == Globals.PathAuditRulesHeight - 1) return Globals.PathAuditRulesPriorBlockTime;
            if (height == Globals.PathAuditRulesHeight) return Globals.PathAuditRulesBlockTime;
            return null;
        }

        /// <summary>
        /// Why this node's block store cannot be judged from, or null when it holds every block from genesis (height 0) to
        /// its highest. Consensus rules read older blocks from the store (a validator's registrations, a topic's creation, the
        /// block of a contract's last update, the blocks the path-audit rules start at), so a node missing one would judge a
        /// block differently from every node that holds it.
        /// </summary>
        public static string? BlockStoreGap()
        {
            var blocks = GetBlocks();
            var count = blocks.LongCount();
            if (count == 0) return null;
            var lowest = blocks.Min("Height").AsInt64;
            var highest = blocks.Max("Height").AsInt64;
            return lowest == 0 && count == highest + 1
                ? null
                : $"the block store holds {count} block(s) for heights {lowest} to {highest}, not every height from genesis once";
        }


        public static Block? GetBlockByHash(string hash)
        {
            var blocks = GetBlocks();
            var block = blocks.Query().Where(x => x.Hash == hash).FirstOrDefault();
            return block;
        }
        /// <summary>
        /// The stored block with the highest height. Never the one stored last by its id: the store makes an id from the clock,
        /// so after the clock was set back a newer block has a lower one, and a restart took an old block for the tip.
        /// </summary>
        public static Block GetLastBlock()
        {
            var blockchain = GetBlocks();
            var block = blockchain.FindOne(LiteDB.Query.All("Height", LiteDB.Query.Descending));
            return block;
        }
        public static long GetHeight()
        {
            var lastBlock = GetLastBlock();
            if(lastBlock != null)
            {
                return lastBlock.Height;
            }
            return -1;
            
        }
        public static bool ValidateSpecialBlock(Block block)
        {
            var txList = block.Transactions.ToList();

            var blkRwdCnt = txList.Where(x => x.FromAddress == "Coinbase_BlkRwd").Count();
            var feeRemovalCheck = txList.Exists(x => x.FromAddress == "Coinbase_TrxFees");

            if (feeRemovalCheck)
                return false;
            

            if (blkRwdCnt > 2)
                return false;
            

            var valRewardCheck = txList.Where(x => x.FromAddress == "Coinbase_BlkRwd" && x.ToAddress == block.Validator).FirstOrDefault();
            if(valRewardCheck?.Amount > 0.00M)
                return false;
            

            var specialRewardCheck = txList.Where(x => x.FromAddress == "Coinbase_BlkRwd" && x.ToAddress == Globals.GenesisValidator).FirstOrDefault();
            if(specialRewardCheck == null) 
                return false;

            var networkBalance = AccountStateTrei.GetNetworkTotal();

            //Leaving room for marginal error. Only 1k tho.
            if (networkBalance + specialRewardCheck.Amount > 200_001_000)
                return false;

            return true;
        }
        public static bool ValidateBlock(Block block)
        {
            // NEW-16 / NEW-25: the coinbase shape applies at every height, including the special block (which returned
            // before any coinbase check). The special block's coinbases skip the reward/recipient checks below, so their
            // contents are bound to their hashes there. NEW-25 (correction): only there - decimal scale is not preserved
            // in storage, and 2,262,322 mainnet coinbases (399,792; 811,860-3,074,180) do not recompute.
            // From TransactionsAsWrittenHeight the block's root covers them, which every caller has compared, and they have
            // its spelling instead of the one their hash was taken over: the hash is asked for below it, and in a first block.
            if (block.Transactions.Any(tx => Services.LedgerIntegrityRules.IsCoinbase(tx)
                && (Services.LedgerIntegrityRules.CoinbaseShape(tx) != null
                    || (block.Height == Globals.SpecialBlockHeight && (block.Height < Globals.TransactionsAsWrittenHeight || block.Height == 0)
                        && Services.LedgerIntegrityRules.ContentMatchesHash(tx) != null))))
                return false;

            if (block.Height == Globals.SpecialBlockHeight)
                return true;

            bool result = false;

            var txList = block.Transactions.ToList();

            var blkRwdCnt = txList.Where(x => x.FromAddress == "Coinbase_BlkRwd").Count();
            var feeRemovalCheck = txList.Exists(x => x.FromAddress == "Coinbase_TrxFees");

            if(feeRemovalCheck)
            {
                return result;
            }

            if(blkRwdCnt > 1)
            {
                return result;
            }

            // NEW-16: coinbase transactions are applied like any other; they must be plain TX records with no Data.
            if (txList.Any(tx => Services.LedgerIntegrityRules.CoinbaseShape(tx) != null))
            {
                return result;
            }

            foreach(var tx in txList)
            {
                if (tx.FromAddress == "Coinbase_TrxFees")
                {
                    //validating fees to ensure block is not malformed.
                    result = tx.Amount == txList.Sum(y => y.Fee) ? true : false;
                    if (result == false)
                    {
                        break;
                    }
                }
                if (tx.FromAddress == "Coinbase_BlkRwd")
                {
                    //validating block reward to ensure block is not malformed.
                    result = block.Version < 4 ? tx.Amount == GetBlockReward() ? true : false : tx.Amount == 0.0M ? true : false;
                    //ensures the reward person is the validator themselves.
                    result = result != true ? false : tx.ToAddress == block.Validator ? true : false;

                    if (result == false)
                    {
                        break;
                    }
                }
            }
            
            return result;
        }
        /// <summary>
        /// Thrown by <see cref="AddBlock"/> when the block was not stored. Its caller rolls the block's writes back and
        /// refuses it, so no state is applied for a block the store does not hold.
        /// </summary>
        public sealed class BlockNotStoredException : Exception
        {
            public BlockNotStoredException(long height, string why, Exception? inner = null) : base($"block {height} was not stored: {why}", inner) { }
        }

        /// <summary>Tests only: the block's write is reported failed, as the store's write wrappers report one they swallowed.</summary>
        internal static Func<bool>? FailBlockInsertForTests;

        /// <summary>
        /// Stores the block, then moves the tip to it. Returns only when the block is stored: otherwise it throws
        /// (<see cref="BlockNotStoredException"/>, or MembershipChain.RowWriteException for its row), and the tip, the header
        /// and the store are as they were. The tip used to move first, and a failed write was logged and swallowed (twice: the
        /// store's write wrapper swallows it too), so the caller applied the state of a block the node did not hold.
        /// </summary>
        public static Task AddBlock(Block block, bool notifyCLI = false) =>
            StoreBlock(block, notifyCLI, createGenesis: false);

        // A LiteDB transaction belongs to the thread that opened it. Wait for the pool and the
        // block lock first, then write the local genesis and its accounts without yielding.
        private static void StoreGenesis(ILiteCollection<Block> blocks, Block block)
        {
            using var writes = new DbExtensions.FailureScope(DbContext.RSRV_BLOCKS, DbContext.RSRV_WSTATE_TREI, DbContext.RSRV_ASTATE_TREI);
            try
            {
                DbContext.BeginTrans();
                blocks.InsertSafe(block);
                if (writes.Count == 0) StateData.CreateGenesisWorldTrei(block);
                if (writes.Count != 0) throw new BlockNotStoredException(0, "could not write the first block and its state");
                DbContext.Commit();
            }
            catch
            {
                DbContext.Rollback("Creating the first block");
                throw;
            }
        }

        private static async Task StoreBlock(Block block, bool notifyCLI, bool createGenesis)
        {
            GenesisRules.RequireMatch(block);
            while(Globals.TreisUpdating)
            {
                await Task.Delay(200);
                //prevents new block from being added while treis are updating
            }

            await BlockAddLock.WaitAsync();

            var stored = false;
            try
            {
                var blocks = GetBlocks();
                // Validation takes only the block after the tip, so a block stored at this height means the store is ahead
                // of the tip. Returning as though this block had been stored let its caller apply its state again.
                // Whether there is one is asked of the index: no stored block is read, and one without a hash counts too.
                if (blocks.Exists(DbQuery.EQ("Height", block.Height)))
                    throw new BlockNotStoredException(block.Height, $"the store already holds block {StoredBlockHashAt(block.Height)} at this height, ahead of the tip {Globals.LastBlock?.Height}; a restart reads the tip from the store");

                // The watcher checks the received entries after a successful write. Only the
                // reduced certificate belongs on disk and on the tip.
                var received = block.ConsensusCertificate?.Attestations;
                Services.BlockStaging.TrimStoredCertificate(block);

                // The membership records it carries are noted first: a block is never stored without them, and a failure
                // here leaves the block unwritten and the tip where it was (MembershipChain.WriteRow).
                // The election or reset it carries is outside its hash, signatures included; a run's signatures are part of it.
                if (block.MembershipRecord is { } carried)
                    block.MembershipRecord = Services.MembershipRecordForm.Stored(carried, Services.MembershipRecordForm.SignersOf(carried, null));
                block.MembershipRun = block.MembershipRun?.Select(r => r == null ? r! : Services.MembershipRecordForm.WithoutUnsignedFields(r)).ToList();
                Services.MembershipChain.WriteRow(block);
                Services.BlockApplyRecord.BeforeStoring(block);
                block.SetTextsOutsideTheHash(); // the store keeps the block's own, whatever the copy received carried
                foreach (var tx in block.Transactions) Block.SetFieldsOutsideTheRoot(block.Height, tx); // a first block is stored without having been judged by its transactions

                // The store's write wrappers log a failed write and return as if it had landed: the failure is counted here.
                using (var writes = new DbExtensions.FailureScope(DbContext.RSRV_BLOCKS))
                {
                    if (FailBlockInsertForTests?.Invoke() == true)
                        DbExtensions.NoteFailure(DbContext.RSRV_BLOCKS);
                    else if (createGenesis)
                        StoreGenesis(blocks, block);
                    else
                        await blocks.InsertSafeAsync(block);
                    if (writes.Count > 0)
                        throw new BlockNotStoredException(block.Height, $"{writes.Count} write(s) to the block store failed");
                }
                stored = true;

                // Stored: only now does the tip move to it.
                StagedBlockArrival.Taken(block);
                Globals.LastBlock = block;
                Globals.LastBlockProducedTick = Environment.TickCount64;
                var currentTime = TimeUtil.GetTime();
                Globals.BlockTimeDiff = currentTime - Globals.LastBlockAddedTimestamp;
                Globals.LastBlockAddedTimestamp = currentTime;
                VreeElection.NoteArrival(block.Height, currentTime, block.Timestamp);
                VreeElection.NoteReached(block, currentTime);

                Blockchain.AddBlockHeader(block);

                if (Globals.ValidatorAddress == block.Validator)
                    Globals.LastWonBlock = block;

                _ = BlockDiffService.UpdateQueue(Globals.BlockTimeDiff);
                _ = ValidatorService.UpdateActiveValidators(block);

                Services.MembershipChain.AfterCommit(block); // this node's records and caster pool follow the chain
                Services.EvidenceWatcher.SawBlock(block, received);
                Services.ReserveCallsLeftOut.SawBlock(block); // node-local: what it has not of this node's own block for its height

                if (notifyCLI)
                {
                    if (!Globals.BasicCLI)
                    {
                        ConsoleWriterService.OutputSameLineMarked(($"Time: [yellow]{DateTime.Now}[/] | Block [green]({block.Height})[/] added from: [purple]{block.Validator}[/] | Delay: [aqua]{Globals.BlockTimeDiff}[/]/s"));
                    }
                    else
                    {
                        ConsoleWriterService.OutputSameLineMarked($"Time: [yellow]{DateTime.Now}[/] | Block [green]({block.Height})[/]");
                    }
                }
            }
            catch (Services.MembershipChain.RowWriteException)
            {
                throw; // the block was not written: its validation must not go on as if it had been
            }
            catch (BlockNotStoredException ex)
            {
                ErrorLogUtility.LogError(ex.Message, "BlockchainData.AddBlock()");
                throw;
            }
            catch (Exception ex) when (!stored)
            {
                ErrorLogUtility.LogError($"Error Adding Block to chain. Error: {ex}", "BlockchainData.AddBlock()");
                throw new BlockNotStoredException(block.Height, ex.Message, ex);
            }
            catch (Exception ex)
            {
                // The block is stored and the tip is on it: what failed after (the header, this node's records) is logged.
                ErrorLogUtility.LogError($"Error after adding block {block.Height} to chain. Error: {ex}", "BlockchainData.AddBlock()");
            }
            finally
            {
                BlockAddLock.Release();
            }
        }
        private static decimal GetTotalFees(List<Transaction> txs)
        {
            var totFee = txs.AsEnumerable().Sum(x => x.Fee);
            return totFee;
        }

        public static IEnumerable<Block> GetBlocksByValidator(string address)
        {

            var blocks = DbContext.DB.GetCollection<Block>(DbContext.RSRV_BLOCKS);            
            var query = blocks.Query()
                .OrderByDescending(x => x.Height)
                .Where(x => x.Validator == address)
                .Limit(20).ToEnumerable();
            return query;
        }

            public static void PrintBlock(Block block)
        {
            Console.WriteLine("\n===========\nBlock Info:");
            Console.WriteLine(" * Chain Reference.: {0}", ChainRef);
            Console.WriteLine(" * Block Height....: {0}", block.Height);
            Console.WriteLine(" * Version         : {0}", block.Version);
            Console.WriteLine(" * Previous Hash...: {0}", block.PrevHash);
            Console.WriteLine(" * Hash            : {0}", block.Hash);
            Console.WriteLine(" * Merkle Hash.....: {0}", block.MerkleRoot);
            Console.WriteLine(" * State Hash......: {0}",  block.StateRoot);
            Console.WriteLine(" * Timestamp       : {0}", TimeUtil.ToDateTime(block.Timestamp));
            Console.WriteLine(" * Chain Validator : {0}", block.Validator);
            Console.WriteLine(" * Validator Ans.  : {0}", block.ValidatorAnswer);

            Console.WriteLine(" * Number Of Tx(s) : {0}", block.NumOfTx);
            Console.WriteLine(" * Amount...........: {0}", block.TotalAmount);
            Console.WriteLine(" * Reward          : {0}", block.TotalReward);
            Console.WriteLine(" * Size............: {0}", block.Size);
            Console.WriteLine(" * Craft Time      : {0}", block.BCraftTime);

            Console.WriteLine($"");
            Console.WriteLine("\n===========\nBlock Metrics:");
            var currentTime = TimeUtil.GetTime();
            var currentDiff = (currentTime - Globals.LastBlockAddedTimestamp).ToString();
            Console.WriteLine($"Block Diff Avg: {BlockDiffService.CalculateAverage().ToString("#.##")} secs. Avg of: {Globals.BlockDiffQueue.Count()}/3456 Blocks.");
            Console.WriteLine($"Block Last Received: {Globals.LastBlockAddedTimestamp.ToLocalDateTimeFromUnix()}");
            Console.WriteLine($"Block Last Delay: {Globals.BlockTimeDiff}");
            Console.WriteLine($"Current block delay: {currentDiff}");
            

        }
    }
}
