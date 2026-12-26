using NBitcoin;
using VerifiedXCore.Bitcoin.ElectrumX;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Bitcoin.Services
{
    public class AddressSyncService
    {
        public static async Task SyncAddress(string address)
        {
            // One handshaked client for the whole sync. (The old loop ran the sync even on a client whose handshake
            // had just failed, and saved the failed balance lookup as zero.)
            using var client = await ElectrumServerPool.GetClientAsync();
            if (client == null)
                return;

            await GetBalance(client, address);
            await GetTxHistory(client, address);
            await Getinputs(client, address);
        }
        private static async Task GetBalance(Client client, string address)
        {
            var balance = await client.GetBalance(address, false);
            if (!client.LastCallSucceeded)
                return; // no answer is not a zero balance: keep what is stored
            var btcAccount = BitcoinAccount.GetBitcoin()?.FindOne(x => x.Address == address);
            if (btcAccount != null)
            {
                btcAccount.Balance = balance.Confirmed / 100_000_000M;
                BitcoinAccount.GetBitcoin()?.UpdateSafe(btcAccount);
            }
        }

        public static async Task GetTxHistory(Client client, string address)
        {
            var history = await client.GetHistory(address);
            if (history?.Count > 0) // (none is given as an empty one)
            {
                var pass = new AddressPass(client, address, history);
                foreach (var bTx in history)
                {
                    if (bTx.Height > 0)
                    {
                        if (await pass.ReadAsync(bTx.TxHash) is not { } read)
                            continue;

                        var blockHeader = await client.GetBlockHeaderHex(bTx.Height);
                        if (blockHeader != null)
                        {
                            var timestampHex = blockHeader.Hex.Substring(136, 8);

                            // Reverse the byte order (little-endian to big-endian)
                            var reversedTimestampHex = string.Join("", Enumerable.Range(0, 4).Select(i => timestampHex.Substring(i * 2, 2)).Reverse());

                            // Convert the reversed hex string to Unix timestamp
                            var timestampUnix = TimeUtil.GetTime(reversedTimestampHex);
                            var (rawTx, tx, isOutgoing, fee) = read;
                            var bitcoinAddress = VerifiedXCore.Utilities.BoundedDecode.BitcoinAddress(address, Globals.BTCNetwork);

                            var fromAddress = "";
                            var toAddress = "";
                            var amount = 0.0M;
                            foreach (var output in tx.Outputs)
                            {
                                var outputAddress = output.ScriptPubKey.GetDestinationAddress(Globals.BTCNetwork);
                                if (outputAddress == null) continue; // it pays no address

                                // Heuristic: if the address is not the sender's address, it's likely a recipient
                                if (outputAddress == bitcoinAddress && isOutgoing)
                                {
                                    fromAddress = address;
                                    toAddress = outputAddress.ToString();
                                }
                                if (outputAddress != bitcoinAddress && isOutgoing)
                                {
                                    amount = output.Value.ToUnit(MoneyUnit.BTC);
                                }

                                if (outputAddress != bitcoinAddress && !isOutgoing)
                                {
                                    fromAddress = outputAddress.ToString();
                                    toAddress = address;
                                }
                                if (outputAddress == bitcoinAddress && !isOutgoing)
                                {
                                    amount = output.Value.ToUnit(MoneyUnit.BTC);
                                }
                            }

                            var nTx = new BitcoinTransaction
                            {
                                Amount = amount,
                                BitcoinUTXOs = new List<BitcoinUTXO>(),
                                Fee = fee.ToUnit(MoneyUnit.BTC),
                                FeeRate = 0,
                                FromAddress = fromAddress,
                                ToAddress = toAddress,
                                Hash = bTx.TxHash,
                                IsConfirmed = true,
                                ConfirmedHeight = bTx.Height,
                                Signature = rawTx,
                                Timestamp = timestampUnix,
                                TransactionType = isOutgoing ? BTCTransactionType.Send : BTCTransactionType.Receive,
                            };

                            BitcoinTransaction.SaveBitcoinTX(nTx);
                        }
                    }
                }
                pass.End();
            }
        }

        private static async Task Getinputs(Client client, string address)
        {
            var transactions = await client.GetListUnspent(address, false);
            if (transactions?.Count > 0)
            {
                var walletUtxoList = BitcoinUTXO.GetUTXOs(address);
                if (walletUtxoList != null)
                {
                    var utxoList = transactions;
                    if (utxoList?.Count > 0)
                    {
                        foreach (var item in utxoList)
                        {
                            var nUTXO = new BitcoinUTXO
                            {
                                Address = address,
                                IsUsed = false,
                                TxId = item.TxHash,
                                Value = (long)item.Value,
                                Vout = (int)item.TxPos
                            };

                            BitcoinUTXO.SaveBitcoinUTXO(nUTXO, true);
                        }
                    }
                }
                else
                {
                    if (transactions?.Count > 0)
                    {
                        foreach (var item in transactions)
                        {
                            var nUTXO = new BitcoinUTXO
                            {
                                Address = address,
                                IsUsed = false,
                                TxId = item.TxHash,
                                Value = (long)item.Value,
                                Vout = (int)item.TxPos
                            };

                            BitcoinUTXO.SaveBitcoinUTXO(nUTXO, true);
                        }
                    }
                }
            }
        }
    }
}
