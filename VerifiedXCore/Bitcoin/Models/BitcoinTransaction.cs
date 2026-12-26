using LiteDB;
using NBitcoin;
using VerifiedXCore.Data;
using VerifiedXCore.Utilities;
using System.ComponentModel.DataAnnotations;
using System.Runtime.CompilerServices;

namespace VerifiedXCore.Bitcoin.Models
{
    public class BitcoinTransaction
    {
        #region Variables
        public ObjectId Id { get; set; }
        public string Hash { get; set; }
        public string ToAddress { get; set; }
        public string FromAddress { get; set; }
        public decimal Amount { get; set; }
        public decimal Fee { get; set; }
        public long Timestamp { get; set; }
        public string Signature { get; set; }
        public bool IsConfirmed { get; set; }
        public int ConfirmedHeight { get; set; }
        public BTCTransactionType TransactionType { get; set; }
        public long FeeRate { get; set; }
        public List<BitcoinUTXO> BitcoinUTXOs { get; set; }

        #endregion

        #region BitcoinTransaction DB
        public static LiteDB.ILiteCollection<BitcoinTransaction>? GetBitcoinTX()
        {
            try
            {
                var bitcoin = DbContext.DB_Bitcoin.GetCollection<BitcoinTransaction>(DbContext.RSRV_BITCOIN_TXS);
                return bitcoin;
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError(ex.ToString(), "BitcoinTransaction.GetBitcoinTX()");
                return null;
            }

        }

        #endregion

        #region Save Bitcoin TX
        /// <summary>Whether the transaction is stored, by this or already before.</summary>
        public static bool SaveBitcoinTX(BitcoinTransaction btcUTXO)
        {
            var bitcoin = GetBitcoinTX();
            if (bitcoin == null)
            {
                ErrorLogUtility.LogError("GetBitcoinTX() returned a null value.", "BitcoinTransaction.GetBitcoinTX()");
            }
            else
            {
                // (The database keeps an empty address as none.)
                var same = bitcoin.Query().Where(x => x.Hash == btcUTXO.Hash).Select(x => new { x.Id, x.FromAddress, x.ToAddress }).ToEnumerable()
                    .Select(x => (x.Id, From: x.FromAddress ?? "", To: x.ToAddress ?? "")).ToList();
                if (same.Any(x => x.From == (btcUTXO.FromAddress ?? "") && x.From + x.To != ""))
                    return true;
                if (bitcoin.InsertSafe(btcUTXO) == null)
                    return false;

                // Rows with neither address, which earlier versions stored at every pass, are found under no address: this one takes their place.
                foreach (var lost in same.Where(x => x.From + x.To == ""))
                    bitcoin.DeleteSafe(lost.Id);
                return true;
            }

            return false;

        }
        #endregion

        #region Update Bitcoin TX
        public static bool UpdateBitcoinTX(BitcoinTransaction btcUTXO)
        {
            var bitcoin = GetBitcoinTX();
            if (bitcoin == null)
            {
                ErrorLogUtility.LogError("GetBitcoinTX() returned a null value.", "BitcoinTransaction.GetBitcoinTX()");
            }
            else
            {
                var utxo = bitcoin.FindOne(x => x.Hash == btcUTXO.Hash && x.FromAddress == btcUTXO.FromAddress);
                if (utxo != null)
                {
                    bitcoin.UpdateSafe(btcUTXO);
                    return true;
                }
                
            }

            return false;

        }
        #endregion

        #region Get Bitcoin Address TX List
        public static List<BitcoinTransaction> GetTXs(string address, bool unconfirmedOnly = false)
        {
            List<BitcoinTransaction> txList = new List<BitcoinTransaction>();
            var bitcoin = GetBitcoinTX();
            if (bitcoin == null)
            {
                ErrorLogUtility.LogError("GetTXs() returned a null value.", "BitcoinTransaction.GetTXs()");
            }
            else
            {
                var tx = bitcoin.Find(x => x.FromAddress == address || x.ToAddress == address);
                if (tx.Any())
                {
                    txList = tx.ToList();
                    return txList;
                }
                else
                {
                    return txList;
                }
            }

            return txList;

        }
        #endregion

        #region Get what is stored for an address
        /// <summary>The stored transactions of an address by hash, and whether each is in a block. Their text is not read: who sends to an address chooses how long that is.</summary>
        public static Dictionary<string, (ObjectId Id, bool InABlock)> GetStored(string address)
        {
            var stored = new Dictionary<string, (ObjectId Id, bool InABlock)>(StringComparer.Ordinal);
            if (GetBitcoinTX() is not { } bitcoin)
                return stored;
            foreach (var tx in bitcoin.Query().Where(x => x.FromAddress == address || x.ToAddress == address).Select(x => new { x.Id, x.Hash, x.IsConfirmed, x.ConfirmedHeight }).ToEnumerable())
                stored.TryAdd(tx.Hash, (tx.Id, tx.IsConfirmed || tx.ConfirmedHeight != 0));
            return stored;
        }
        #endregion

        #region Get Bitcoin TX List
        public static List<BitcoinTransaction> GetAllTXs(List<string>? tokenAddressList = null)
        {
            List<BitcoinTransaction> txList = new List<BitcoinTransaction>();
            var bitcoin = GetBitcoinTX();
            if (bitcoin == null)
            {
                ErrorLogUtility.LogError("GetTXs() returned a null value.", "BitcoinTransaction.GetTXs()");
            }
            else
            {
                if(tokenAddressList == null)
                {
                    var tx = bitcoin.FindAll();
                    if (tx.Any())
                    {
                        txList = tx.ToList();
                        return txList;
                    }
                    else
                    {
                        return txList;
                    }
                }
                else
                {
                    if( tokenAddressList?.Count() > 0)
                    {
                        var tx = bitcoin.Query().Where(x => !tokenAddressList.Contains(x.FromAddress) && !tokenAddressList.Contains(x.ToAddress)).ToList();
                        if (tx.Any())
                        {
                            txList = tx.ToList();
                            return txList;
                        }
                        else
                        {
                            return txList;
                        }
                    }
                    
                }
                
            }

            return txList;

        }
        #endregion

        #region Get Bitcoin TX
        public static async Task<BitcoinTransaction?> GetTX(string txHash)
        {
            List<BitcoinTransaction> txList = new List<BitcoinTransaction>();
            var bitcoin = GetBitcoinTX();
            if (bitcoin == null)
            {
                ErrorLogUtility.LogError("GetTX() returned a null value.", "BitcoinTransaction.GetTX()");
            }
            else
            {
                var tx = bitcoin.FindOne(x => x.Hash == txHash);
                if (tx != null)
                {
                    return tx;
                }
                else
                {
                    return null;
                }
            }

            return null;

        }
        #endregion
    }

    #region Enum
    public enum BTCTransactionType
    {
        Send,
        Receive,
        Replaced,
        MultiSigSend,
        SameWalletTransaction
    }
    #endregion
}
