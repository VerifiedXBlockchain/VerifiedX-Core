using LiteDB;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using System.Data.Common;
using System.Transactions;

namespace VerifiedXCore.Utilities
{
    public class BlockchainRescanUtility
    {
        public static async Task<bool> ValidateBlock(Block block, bool blockDownloads = false)
        {
            using var judging = Services.MembershipChain.Judging(block);
            bool result = false;

            if (block == null) return result; //null block submitted. reject 

            if (block.Height == 0)
            {
                //Genesis Block
                result = true;
                //StateData.UpdateTreis(block);
                return result;
            }

            var verifyBlockSig = SignatureService.VerifySignature(block.Validator, block.Hash, block.ValidatorSignature);

            //validates the signature of the validator that crafted the block
            if (verifyBlockSig != true)
            {
                return result;//block rejected due to failed validator signature
            }
            //Validates that the block has same chain ref
            if (block.ChainRefId != BlockchainData.ChainRef)
            {
                return result;//block rejected due to chainref difference
            }

            var newBlock = new Block
            {
                Height = block.Height,
                Timestamp = block.Timestamp,
                Transactions = block.Transactions,
                Validator = block.Validator,
                ChainRefId = block.ChainRefId,
                VrfProof = block.VrfProof,
                VrfMix = block.VrfMix,
                MembershipRun = block.MembershipRun,
            };

            newBlock.Rebuild(block);

            //This will also check that the prev hash matches too
            if (!newBlock.Hash.Equals(block.Hash))
            {
                return result;//block rejected
            }

            if (newBlock.MerkleRoot == null || !newBlock.MerkleRoot.Equals(block.MerkleRoot))
            {
                return result;//block rejected
            }

            if (Services.MembershipChain.RunRefusal(block) != null)
                return result;

            if (block.Height != 0)
            {
                var blockCoinBaseResult = BlockchainData.ValidateBlock(block); //this checks the coinbase tx

                //Need to check here the prev hash if it is correct!

                if (blockCoinBaseResult == false)
                    return result;//block rejected

                if (block.Transactions.Count() > 0)
                {
                    //validate transactions.
                    bool rejectBlock = false;
                    LedgerIntegrityRules.NormalizeTransactionHeights(block); // as validation and apply do
                    foreach (Models.Transaction transaction in block.Transactions)
                    {
                        if (transaction.FromAddress != "Coinbase_TrxFees" && transaction.FromAddress != "Coinbase_BlkRwd")
                        {
                            // Historical block context: pass the height so bridge validation uses the
                            // block's gate and never consults the live Base RPC for an old block.
                            var txResult = await TransactionValidatorService.VerifyTX(transaction, blockDownloads, blockHeight: block.Height);
                            rejectBlock = txResult.Item1 == false ? rejectBlock = true : false;
                        }
                        else
                        {
                            //do nothing as its the coinbase fee
                        }

                        if (rejectBlock)
                            break;
                    }
                    if (rejectBlock)
                        return result;//block rejected due to bad transaction(s)


                    result = true;
                    
                }

                return result;//block accepted
            }
            else
            {
                //Genesis Block
                result = true;
                //StateData.UpdateTreis(block);
                return result;
            }
            //Need to add validator validation method.

        }

        /// <summary>The scans that run or wait, by what they look for.</summary>
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<(string Address, string? Reserve), byte> Asked = new();
        /// <summary>How many scans run at a time: each holds four look-ups of the blocks open, outside what requests may take of the store.</summary>
        private static readonly SemaphoreSlim Turns = new(2);

        /// <summary>
        /// Looks through every block for an address's transactions. One scan at a time for an address, whoever asks: a second one would read
        /// the same blocks. Those of other addresses wait for their turn.
        /// </summary>
        public static async Task RescanForTransactions(string address, string? rAddress = null)
        {
            if (!Asked.TryAdd((address, rAddress), 0)) return;
            try
            {
                await Turns.WaitAsync();
                try { Rescan(address, rAddress); }
                finally { Turns.Release(); }
            }
            finally { Asked.TryRemove((address, rAddress), out _); }
        }

        private static void Rescan(string address, string? rAddress)
        {
            var blocks = BlockchainData.GetBlocks();
            var height = Convert.ToInt32(Globals.LastBlock.Height);

            LogUtility.Log($"Scanning started for address: {address} up to height: {height}", "BlockchainRescanUtility.RescanForTransactions()-1");

            var integerList = Enumerable.Range(0, height + 1);
            Parallel.ForEach(integerList, new ParallelOptions { MaxDegreeOfParallelism = 4 }, (blockHeight, loopState) =>
            {
                var txs = TransactionData.GetAll();
                var block = blocks.Query().Where(x => x.Height == blockHeight).FirstOrDefault();
                if(block != null) 
                {
                    var fromTxs = rAddress == null ? block.Transactions.Where(from => from.FromAddress == address).ToList() : 
                        block.Transactions.Where(from => from.FromAddress == address || from.FromAddress == rAddress).ToList();

                    var toTxs = rAddress == null ? block.Transactions.Where(to => to.ToAddress == address).ToList() :
                        block.Transactions.Where(to => to.ToAddress == address || to.ToAddress == rAddress).ToList();

                    if(fromTxs.Count > 0)
                    {
                        foreach(var tx in fromTxs)
                        {
                            // A sale completion this account sent uses its bid, as when it was first mined.
                            VerifiedXCore.Models.DST.Bid.MarkUsedByCompletion(tx);
                            tx.Amount = tx.Amount * -1.0M;
                            tx.Fee = tx.Fee * -1.0M;
                            tx.TransactionStatus = Models.TransactionStatus.Success;
                            var txCheck = txs.FindOne(x => x.Hash == tx.Hash);
                            if (txCheck == null)
                            {
                                txs.InsertSafe(tx);
                            }
                        }
                    }

                    if(toTxs.Count > 0)
                    {
                        foreach (var tx in toTxs)
                        {
                            var txCheck = txs.FindOne(x => x.Hash == tx.Hash);
                            if (txCheck == null)
                            {
                                tx.TransactionStatus = Models.TransactionStatus.Success;
                                txs.InsertSafe(tx);
                            }
                        }
                    }
                }
            });
            LogUtility.Log($"Scanning completed for address: {address}", "BlockchainRescanUtility.RescanForTransactions()-2");
        }

    }
}
