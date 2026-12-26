using System.Collections.Concurrent;
using NBitcoin;
using VerifiedXCore.Bitcoin.ElectrumX;
using VerifiedXCore.Bitcoin.ElectrumX.Results;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Bitcoin.Services
{
    /// <summary>
    /// What one pass of the wallet reads of the transactions of one of its addresses that it has not stored. Anyone can send to an address, so a pass reads only so
    /// much of them (<see cref="LookupAllowance.MostOfAnAddress"/>), one at a time, and the next one goes on from there.
    /// </summary>
    internal sealed class AddressPass
    {
        /// <summary>The addresses whose last pass did not get to the end, with the transactions that are done with. (Not kept over a restart.)</summary>
        private static readonly ConcurrentDictionary<string, HashSet<string>> _unfinished = new(StringComparer.Ordinal);

        /// <summary>Whether the last pass over the address left transactions unread.</summary>
        public static bool IsUnfinished(string address) => _unfinished.ContainsKey(address);

        private readonly Client _client;
        private readonly string _address;
        private readonly Script _script;
        private readonly HashSet<string> _history;
        private readonly HashSet<string> _done;
        private readonly LookupAllowance _allowance = LookupAllowance.OfAnAddress();
        private bool _begun, _stopped;

        public AddressPass(Client client, string address, IEnumerable<BlockchainScripthashGetHistoryResult> history)
        {
            (_client, _address, _script) = (client, address, BoundedDecode.BitcoinAddress(address, Globals.BTCNetwork).ScriptPubKey);
            _history = history.Select(h => h.TxHash).ToHashSet(StringComparer.Ordinal);
            _done = _unfinished.TryRemove(address, out var done) ? done : new(StringComparer.Ordinal);
        }

        /// <summary>A transaction of the address: whether it spends coins of the address, and its fee (0 when that is not known).</summary>
        public sealed record Read(string Hex, Transaction Tx, bool IsOutgoing, Money Fee);

        /// <summary>
        /// Reads one that is not stored. Null when it was done with in an earlier pass, or this pass has ended. The first of a pass has all of its allowance, so
        /// the next would get no further with it: it is taken without its fee when it is known whether the address sent it, and left out when not.
        /// </summary>
        public async Task<Read?> ReadAsync(string txid)
        {
            if (_stopped || _done.Contains(txid))
                return null;
            var first = !_begun;
            _begun = true;
            var read = await ReadAsync(txid, first);
            if (read == null && !first)
                _stopped = true;
            else
                _done.Add(txid);
            return read;
        }

        /// <summary>The pass has gone through the history.</summary>
        public void End()
        {
            if (_stopped)
                _unfinished[_address] = _done;
        }

        private async Task<Read?> ReadAsync(string txid, bool withoutFee)
        {
            try
            {
                if (await GetAsync(txid) is not { } given)
                    return null;
                var (tx, isOutgoing, spent) = (given.Tx, false, Money.Zero);
                if (tx.IsCoinBase)
                    return new Read(given.Hex, tx, false, Money.Zero);
                // What made a coin of the address paid it, so that is in the history too: those first.
                foreach (var made in tx.Inputs.Select(i => i.PrevOut).GroupBy(o => o.Hash).OrderByDescending(m => _history.Contains(m.Key.ToString())))
                {
                    if (await GetAsync(made.Key.ToString()) is not { Tx: var previous })
                        return withoutFee && (isOutgoing || !_history.Contains(made.Key.ToString())) ? new Read(given.Hex, tx, isOutgoing, Money.Zero) : null;
                    foreach (var coin in made.Select(o => previous.Outputs[(int)o.N]))
                    {
                        isOutgoing |= coin.ScriptPubKey == _script;
                        spent += coin.Value;
                    }
                }
                return new Read(given.Hex, tx, isOutgoing, spent - tx.Outputs.Sum(o => o.Value));
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Bitcoin transaction {txid} of {_address} could not be read: {ex.Message}", "AddressPass.ReadAsync()");
                return null;
            }
        }

        /// <summary>One lost connection is no answer: the server is asked once more.</summary>
        private async Task<(string Hex, Transaction Tx)?> GetAsync(string txid)
        {
            var given = await _allowance.ReadAsync(_client, txid);
            return given == null && _allowance.Another && !_client.LastCallAnswered ? await _allowance.ReadAsync(_client, txid) : given;
        }
    }
}
