using Newtonsoft.Json.Linq;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Privacy;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Services
{
    public class TransactionRatingService
    {
        // The per-sender counts below are of the sender's OTHER pooled transactions (x.Hash != tx.Hash): two peers delivering
        // one genuine transaction at once rated it against its own pooled copy, and the second handler deleted it.
        public static async Task<TransactionRating> GetTransactionRating(Transaction tx, bool dstShopTx = false)
        {
            TransactionRating rating = TransactionRating.F;//start at F in the event something is received we don't expected
            try
            {
                if (tx.TransactionType == TransactionType.TX)
                {
                    rating = await TXRating(tx);
                }
                if (tx.TransactionType == TransactionType.ADNR)
                {
                    rating = await ADNRRating(tx);
                }
                if (tx.TransactionType == TransactionType.DSTR)
                {
                    rating = await DecShopRating(tx);
                }
                if (tx.TransactionType == TransactionType.RESERVE)
                {
                    rating = await ReserveRating(tx);
                }

                if (tx.TransactionType == TransactionType.NFT_MINT ||
                    tx.TransactionType == TransactionType.NFT_SALE ||
                    tx.TransactionType == TransactionType.NFT_BURN ||
                    tx.TransactionType == TransactionType.NFT_TX)
                {
                    rating = await NFTRating(tx);
                }
                if (tx.TransactionType == TransactionType.SC_MINT ||
                    tx.TransactionType == TransactionType.SC_BURN ||
                    tx.TransactionType == TransactionType.SC_TX)
                {
                    rating = await SCRating(tx);
                }
                if (tx.TransactionType == TransactionType.TKNZ_MINT ||
                    tx.TransactionType == TransactionType.TKNZ_BURN ||
                    tx.TransactionType == TransactionType.TKNZ_TX)
                {
                    rating = await TKNZRating(tx);
                }
                if (tx.TransactionType == TransactionType.FTKN_MINT ||
                    tx.TransactionType == TransactionType.FTKN_BURN ||
                    tx.TransactionType == TransactionType.FTKN_TX)
                {
                    rating = await FTKNRating(tx);
                }
                if (tx.TransactionType == TransactionType.VOTE_TOPIC)
                {
                    rating = await VoteTopicRating(tx);
                }
                if (tx.TransactionType == TransactionType.VOTE)
                {
                    rating = await VoteRating(tx);
                }
                if (tx.TransactionType == TransactionType.TKNZ_WD_ARB || tx.TransactionType == TransactionType.TKNZ_WD_OWNER)
                {
                    rating = TransactionRating.A;
                }

                // vBTC V2 transaction types — all rated A (high priority, fee-free by design)
                if (PrivateTransactionTypes.IsPrivateTransaction(tx.TransactionType))
                {
                    rating = TransactionRating.A;
                }

                if (tx.TransactionType == TransactionType.VBTC_V2_TRANSFER ||
                    tx.TransactionType == TransactionType.VBTC_V2_CONTRACT_CREATE ||
                    tx.TransactionType == TransactionType.VBTC_V2_VALIDATOR_REGISTER ||
                    tx.TransactionType == TransactionType.VBTC_V2_VALIDATOR_EXIT ||
                    tx.TransactionType == TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT ||
                    tx.TransactionType == TransactionType.VBTC_V2_WITHDRAWAL_REQUEST ||
                    tx.TransactionType == TransactionType.VBTC_V2_WITHDRAWAL_COMPLETE ||
                    tx.TransactionType == TransactionType.VBTC_V2_WITHDRAWAL_CANCEL ||
                    tx.TransactionType == TransactionType.VBTC_V2_COIN_PIN ||
                    tx.TransactionType == TransactionType.VBTC_V2_S3C_VAULT_MOVE ||
                    tx.TransactionType == TransactionType.VALIDATOR_EVIDENCE ||
                    tx.TransactionType == TransactionType.VBTC_V2_WITHDRAWAL_VOTE ||
                    tx.TransactionType == TransactionType.VBTC_V2_BRIDGE_LOCK ||
                    tx.TransactionType == TransactionType.VBTC_V2_BRIDGE_UNLOCK ||
                    tx.TransactionType == TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC ||
                    tx.TransactionType == TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC_COMPLETE ||
                    tx.TransactionType == TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK ||
                    tx.TransactionType == TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC_FAIL || // was never named: rated F, dropped by every peer
                    tx.TransactionType == TransactionType.VBTC_V2_BRIDGE_BURN_REFUND ||
                    VerifiedXCore.Bitcoin.Attestation.BtcAttestTx.IsAttestationType(tx.TransactionType))
                {
                    rating = TransactionRating.A;
                }

                return rating;
            }
            catch(Exception ex)
            {
                //something failed. should not happen unless TX is malformed or malicious, in which case it gets an F and won't be processed.
                ErrorLogUtility.LogError($"Error rating transaction. TXId = {tx.Hash}. Error Message: {ex.ToString()}", "TransactionRatingService.GetTransactionRating(Transaction tx)");
                return rating;
            }
        }

        private static async Task<TransactionRating> NFTRating(Transaction tx)
        {
            TransactionRating rating = TransactionRating.A;
            var pool = TransactionData.GetPool();

            if (pool != null)
            {
                if (pool.Count() > 25)
                {
                    var waiting = TransactionData.WaitingRows(pool, x => x.Hash != tx.Hash && x.FromAddress == tx.FromAddress &&
                    (x.TransactionType == TransactionType.NFT_MINT ||
                        x.TransactionType == TransactionType.NFT_SALE ||
                        x.TransactionType == TransactionType.NFT_BURN ||
                        x.TransactionType == TransactionType.NFT_TX));
                    if (waiting.Count > 25)
                        waiting = SameBlockDebitGuard.StillCovered(waiting, pool); // one its sender can no longer pay fills no place
                    if (waiting.Count > 25)
                    {
                        rating = TransactionRating.F; // Fail. Too many tx's being broadcasted from that address. 
                        // Read whole only to lower their rating, and only those not lowered yet.
                        var txs = TransactionData.WholeRows(pool, waiting.Where(x => x.TransactionRating != TransactionRating.E));
                        txs.ForEach(x =>
                        {
                            x.TransactionRating = TransactionRating.E; // current TXs in mempool have been lowered to protect against spammers
                        });

                        pool.UpdateSafe(txs);
                    }
                    else
                    {
                        rating = TransactionRating.A;
                    }

                }
                else
                {
                    rating = TransactionRating.A;
                }
            }

            return rating;
        }

        private static async Task<TransactionRating> SCRating(Transaction tx)
        {
            TransactionRating rating = TransactionRating.A;
            var pool = TransactionData.GetPool();

            if (pool != null)
            {
                if (pool.Count() > 25)
                {
                    var waiting = TransactionData.WaitingRows(pool, x => x.Hash != tx.Hash && x.FromAddress == tx.FromAddress &&
                    (x.TransactionType == TransactionType.SC_MINT ||
                        x.TransactionType == TransactionType.SC_BURN ||
                        x.TransactionType == TransactionType.SC_TX));
                    if (waiting.Count > 25)
                        waiting = SameBlockDebitGuard.StillCovered(waiting, pool); // one its sender can no longer pay fills no place
                    if (waiting.Count > 25)
                    {
                        rating = TransactionRating.F; // Fail. Too many tx's being broadcasted from that address. 
                        // Read whole only to lower their rating, and only those not lowered yet.
                        var txs = TransactionData.WholeRows(pool, waiting.Where(x => x.TransactionRating != TransactionRating.E));
                        txs.ForEach(x =>
                        {
                            x.TransactionRating = TransactionRating.E; // current TXs in mempool have been lowered to protect against spammers
                        });

                        pool.UpdateSafe(txs);
                    }
                    else
                    {
                        rating = TransactionRating.A;
                    }

                }
                else
                {
                    rating = TransactionRating.A;
                }
            }

            return rating;
        }
        private static async Task<TransactionRating> TKNZRating(Transaction tx)
        {
            TransactionRating rating = TransactionRating.A;
            var pool = TransactionData.GetPool();

            if (pool != null)
            {
                if (pool.Count() > 25)
                {
                    var waiting = TransactionData.WaitingRows(pool, x => x.Hash != tx.Hash && x.FromAddress == tx.FromAddress &&
                    (x.TransactionType == TransactionType.TKNZ_MINT ||
                        x.TransactionType == TransactionType.TKNZ_BURN ||
                        x.TransactionType == TransactionType.TKNZ_TX));
                    if (waiting.Count > 25)
                        waiting = SameBlockDebitGuard.StillCovered(waiting, pool); // one its sender can no longer pay fills no place
                    if (waiting.Count > 25)
                    {
                        rating = TransactionRating.F; // Fail. Too many tx's being broadcasted from that address. 
                        // Read whole only to lower their rating, and only those not lowered yet.
                        var txs = TransactionData.WholeRows(pool, waiting.Where(x => x.TransactionRating != TransactionRating.E));
                        txs.ForEach(x =>
                        {
                            x.TransactionRating = TransactionRating.E; // current TXs in mempool have been lowered to protect against spammers
                        });

                        pool.UpdateSafe(txs);
                    }
                    else
                    {
                        rating = TransactionRating.A;
                    }

                }
                else
                {
                    rating = TransactionRating.A;
                }
            }

            return rating;
        }

        private static async Task<TransactionRating> FTKNRating(Transaction tx)
        {
            TransactionRating rating = TransactionRating.A;
            var pool = TransactionData.GetPool();

            if (pool != null)
            {
                if (pool.Count() > 25)
                {
                    var waiting = TransactionData.WaitingRows(pool, x => x.Hash != tx.Hash && x.FromAddress == tx.FromAddress &&
                    (x.TransactionType == TransactionType.FTKN_MINT ||
                        x.TransactionType == TransactionType.FTKN_BURN ||
                        x.TransactionType == TransactionType.FTKN_TX));
                    if (waiting.Count > 25)
                        waiting = SameBlockDebitGuard.StillCovered(waiting, pool); // one its sender can no longer pay fills no place
                    if (waiting.Count > 25)
                    {
                        rating = TransactionRating.F; // Fail. Too many tx's being broadcasted from that address. 
                        // Read whole only to lower their rating, and only those not lowered yet.
                        var txs = TransactionData.WholeRows(pool, waiting.Where(x => x.TransactionRating != TransactionRating.E));
                        txs.ForEach(x =>
                        {
                            x.TransactionRating = TransactionRating.E; // current TXs in mempool have been lowered to protect against spammers
                        });

                        pool.UpdateSafe(txs);
                    }
                    else
                    {
                        rating = TransactionRating.A;
                    }

                }
                else
                {
                    rating = TransactionRating.A;
                }
            }

            return rating;
        }

        private static async Task<TransactionRating> DecShopRating(Transaction tx)
        {
            TransactionRating rating = TransactionRating.A;
            var pool = TransactionData.GetPool();
            if (pool != null)
            {
                if (pool.Count() > 0)
                {
                    var waiting = TransactionData.WaitingRows(pool, x => x.Hash != tx.Hash && x.FromAddress == tx.FromAddress && x.TransactionType == TransactionType.DSTR);
                    if (waiting.Count > 0)
                    {
                        rating = TransactionRating.F; // Fail. you can only have 1 dec shop mempool item per address 
                    }
                    else
                    {
                        rating = TransactionRating.A;
                    }
                }
                else
                {
                    rating = TransactionRating.A;
                }
            }

            return rating;
        }

        private static async Task<TransactionRating> ReserveRating(Transaction tx)
        {
            TransactionRating rating = TransactionRating.A;
            var pool = TransactionData.GetPool();
            var txData = tx.Data;
            string? hash = null;
            ReserveTransactionType? reserveType = null;
            if (txData != null)
            {
                var jobj = JObject.Parse(txData);
                if (jobj != null)
                {
                    var function = (string?)jobj["Function"];
                    if (function != null)
                    {
                        if (function == "Register()")
                        {
                            reserveType = ReserveTransactionType.Register;
                        }

                        if (function == "CallBack()")
                        {
                            reserveType = ReserveTransactionType.Callback;
                            hash = jobj["Hash"]?.ToObject<string>();
                        }

                        
                        if (function == "Recover()")
                        {
                            reserveType = ReserveTransactionType.Recover;
                        }
                    }
                }
            }

            if (pool != null)
            {
                if (pool.Count() > 0)
                {
                    // Only the sender's reserve transactions are read whole: their Data is compared below.
                    var txs = TransactionData.WholeRows(pool, TransactionData.WaitingRows(pool, x => x.Hash != tx.Hash && x.FromAddress == tx.FromAddress && x.TransactionType == TransactionType.RESERVE));
                    if (txs.Count() > 0)
                    {
                        var dupFoundOrFail = false;
                        foreach(var mTx in txs)
                        {
                            var mtxData = mTx.Data;
                            if(mtxData != null)
                            {
                                var jobj = JObject.Parse(mtxData);
                                if (jobj != null)
                                {
                                    var function = (string?)jobj["Function"];
                                    if(function != null)
                                    {
                                        if (function == "CallBack()")
                                        {
                                            if (reserveType != ReserveTransactionType.Callback)
                                                continue;

                                            string? mHash = jobj["Hash"]?.ToObject<string>();
                                            if (mHash == null)
                                            {
                                                dupFoundOrFail = true;
                                                break;
                                            }
                                            if(mHash == hash)
                                            {
                                                dupFoundOrFail = true;
                                                break;
                                            }

                                        }

                                        if (function == "Register()")
                                        {
                                            if (reserveType != ReserveTransactionType.Register)
                                                continue;
                                        }

                                        if (function == "Recover()")
                                        {
                                            if (reserveType != ReserveTransactionType.Recover)
                                                continue;
                                        }

                                    }
                                }
                            }
                            //scan for same callback hash
                        }
                        rating = dupFoundOrFail ? TransactionRating.F : TransactionRating.A; // Fail. you can only have 1 dec shop mempool item per address 
                    }
                    else
                    {
                        rating = TransactionRating.A;
                    }
                }
                else
                {
                    rating = TransactionRating.A;
                }
            }

            return rating;
        }

        private static async Task<TransactionRating> ADNRRating(Transaction tx)
        {
            TransactionRating rating = TransactionRating.A;
            var pool = TransactionData.GetPool();
            if (pool != null)
            {
                if (pool.Count() > 0)
                {
                    var waiting = TransactionData.WaitingRows(pool, x => x.Hash != tx.Hash && x.FromAddress == tx.FromAddress && x.TransactionType == TransactionType.ADNR);
                    if (waiting.Count > 0)
                    {
                        rating = TransactionRating.F; // Fail. you can only have 1 ADNR per address 
                    }
                    else
                    {
                        rating = TransactionRating.A;
                    }
                }
                else
                {
                    rating = TransactionRating.A;
                }
            }

            return rating;
        }

        private static async Task<TransactionRating> VoteRating(Transaction tx)
        {
            TransactionRating rating = TransactionRating.A;
            var pool = TransactionData.GetPool();

            if (pool != null)
            {
                if (pool.Count() >= 2)
                {
                    var waiting = TransactionData.WaitingRows(pool, x => x.Hash != tx.Hash && x.FromAddress == tx.FromAddress &&
                    (x.TransactionType == TransactionType.VOTE ||
                        x.TransactionType == TransactionType.VOTE_TOPIC));

                    if (waiting.Count > 1)
                    {
                        rating = TransactionRating.F; // Fail. Too many tx's being broadcasted from that address. 
                        // Read whole only to lower their rating, and only those not lowered yet.
                        var txs = TransactionData.WholeRows(pool, waiting.Where(x => x.TransactionRating != rating));
                        txs.ForEach(x =>
                        {
                            x.TransactionRating = rating;
                        });

                        pool.UpdateSafe(txs);
                    }
                    else
                    {
                        rating = TransactionRating.A;
                    }

                }
                else
                {
                    rating = TransactionRating.A;
                }
            }

            return rating;
        }

        private static async Task<TransactionRating> VoteTopicRating(Transaction tx)
        {
            TransactionRating rating = TransactionRating.A;
            var pool = TransactionData.GetPool();

            if (pool != null)
            {
                if (pool.Count() >= 2)
                {
                    var waiting = TransactionData.WaitingRows(pool, x => x.Hash != tx.Hash && x.FromAddress == tx.FromAddress &&
                    (x.TransactionType == TransactionType.VOTE ||
                        x.TransactionType == TransactionType.VOTE_TOPIC));

                    if (waiting.Count > 1)
                    {
                        rating = TransactionRating.F; // Fail. Too many tx's being broadcasted from that address. 
                        // Read whole only to lower their rating, and only those not lowered yet.
                        var txs = TransactionData.WholeRows(pool, waiting.Where(x => x.TransactionRating != rating));
                        txs.ForEach(x =>
                        {
                            x.TransactionRating = rating; 
                        });

                        pool.UpdateSafe(txs);
                    }
                    else
                    {
                        rating = TransactionRating.A;
                    }

                }
                else
                {
                    rating = TransactionRating.A;
                }
            }

            return rating;
        }
        /// <summary>The most other plain transfers of a sender's that wait when one more of it is taken: past them it is rated F.</summary>
        internal const int MostTransfersWaiting = 50;

        private static async Task<TransactionRating> TXRating(Transaction tx)
        {
            TransactionRating rating = TransactionRating.A;
            var pool = TransactionData.GetPool();

            if (tx.Amount >= 0.1M)
            {
                rating = TransactionRating.A;
            }

            if (tx.Amount < 0.1M && tx.Amount >= 0.01M)
            {
                rating = TransactionRating.B;
            }

            if (tx.Amount < 0.01M && tx.Amount >= 0.001M)
            {
                rating = TransactionRating.C;
            }
            if (tx.Amount < 0.001M)
            {
                rating = TransactionRating.D; //low priority tx
            }
            // The pool's count and this sender's rows come from the indexes: loading the whole pool here made every
            // admission cost grow with the pool, refused ones included.
            if (pool != null)
            {
                if (pool.Count() > 50)
                {
                    var waiting = TransactionData.WaitingRows(pool, x => x.Hash != tx.Hash && x.FromAddress == tx.FromAddress && x.TransactionType == TransactionType.TX);
                    if (waiting.Count > MostTransfersWaiting)
                        waiting = SameBlockDebitGuard.StillCovered(waiting, pool); // one its sender can no longer pay fills no place
                    if (waiting.Count > MostTransfersWaiting)
                    {
                        rating = TransactionRating.F; // Fail. Too many tx's being broadcasted from that address. 
                        // Read whole only to lower their rating, and only those not lowered yet.
                        var txs = TransactionData.WholeRows(pool, waiting.Where(x => x.TransactionRating != TransactionRating.E));
                        txs.ForEach(x =>
                        {
                            x.TransactionRating = TransactionRating.E; // current TXs in mempool have been lowered to protect against spammers
                        });

                        pool.UpdateSafe(txs);
                    }
                }
            }

            return rating;
        }
    }
}
