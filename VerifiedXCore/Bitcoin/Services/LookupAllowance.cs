using System.Collections.Concurrent;
using VerifiedXCore.Bitcoin.ElectrumX;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Bitcoin.Services
{
    /// <summary>
    /// How much a balance check reads from Bitcoin servers about the transactions that a vault's completed withdrawals name, with
    /// those they spend. The checks of one pass (a block being filled, a plan over an address's vaults) share one, of which each
    /// vault takes a quarter at most, however often it is checked. It decides only how far a check gets, never what it finds: one
    /// that ran out has no answer, and as what it read is kept (<see cref="CompletedWithdrawalConfirmation"/>), the next pass has
    /// less to read.
    /// </summary>
    public sealed class LookupAllowance
    {
        /// <summary>The bytes one check reads. (Tests lower it.)</summary>
        internal static long MostOfACheck = 16_000_000;
        /// <summary>What a request counts as at least: it takes a connection and its handshake, however short the answer. (Tests lower it.)</summary>
        internal static long LeastOfARequest = 64_000;
        /// <summary>The time a pass that fills a block waits for these answers, but for the look-up it is at: the block waits with it. (Tests lower it.)</summary>
        internal static long MostMsOfAFill = 5_000;
        /// <summary>
        /// The bytes read of an address's transactions, and those before them, in one look or one pass of the wallet over it. Anyone can send to an address,
        /// as many and as long ones as they pay for. (Tests lower it.)
        /// </summary>
        internal static long MostOfAnAddress = 32_000_000;

        private readonly (long Bytes, long Ms) _most;
        private readonly LookupAllowance? _pass;
        private readonly ConcurrentDictionary<string, LookupAllowance> _ofVaults = new(StringComparer.Ordinal);
        private long _bytes, _ms;

        /// <summary>
        /// The looks at vaults of a pass that fills a block, by deposit address and the servers left out: each is one for all the transactions
        /// on the vault, however many wait. Null in any other pass.
        /// </summary>
        internal readonly ConcurrentDictionary<(string Address, string Without), VaultHistory>? Looks;

        private LookupAllowance(long bytes, long ms, LookupAllowance? pass, bool fillsABlock = false)
        {
            _most = (_bytes, _ms) = (bytes, ms);
            _pass = pass;
            if (fillsABlock) Looks = new();
        }

        /// <summary>For the checks of one pass. A block waits for the pass that fills it, so that one reads less, and not for long.</summary>
        internal static LookupAllowance OfAPass(bool fillsABlock) => fillsABlock ? new(MostOfACheck, MostMsOfAFill, null, fillsABlock) : new(4 * MostOfACheck, long.MaxValue, null);

        /// <summary>For one check, which is part of <paramref name="pass"/>, with the others of the same <paramref name="vault"/>, or stands alone (null).</summary>
        internal static LookupAllowance OfACheck(LookupAllowance? pass, string? vault) =>
            pass == null ? new(MostOfACheck, long.MaxValue, null) : pass._ofVaults.GetOrAdd(vault ?? string.Empty, _ => new(pass._most.Bytes / 4, pass._most.Ms / 4, pass));

        /// <summary>For one look at the transactions of an address, or as many as <paramref name="looks"/> of them.</summary>
        internal static LookupAllowance OfAnAddress(int looks = 1) => new(looks * MostOfAnAddress, long.MaxValue, null);

        /// <summary>
        /// Reads a transaction from the server the look is at and counts it. It is checked against its txid: a server cannot substitute its contents. Null when the
        /// server gives none, and when the allowance is used up: then nothing is asked.
        /// </summary>
        internal async Task<(string Hex, NBitcoin.Transaction Tx)?> ReadAsync(Client client, string txid)
        {
            if (!Another) return null;
            var hex = (await client.GetRawTx(txid))?.RawTx;
            Took(client.LastAnswerBytes, 0);
            if (hex == null) return null;
            var tx = NBitcoin.Transaction.Parse(hex, Globals.BTCNetwork);
            return string.Equals(tx.GetHash().ToString(), txid, StringComparison.OrdinalIgnoreCase) ? (hex, tx) : null;
        }

        /// <summary>As <see cref="ReadAsync"/>, and null also when what the server gives is no transaction. One lost connection is no answer: it is asked once more then.</summary>
        internal async Task<(string Hex, NBitcoin.Transaction Tx)?> ReadOrAskAgainAsync(Client client, string txid)
        {
            try
            {
                var given = await ReadAsync(client, txid);
                return given == null && Another && !client.LastCallAnswered ? await ReadAsync(client, txid) : given;
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Bitcoin transaction {txid} could not be read: {ex.Message}", "LookupAllowance.ReadOrAskAgainAsync()");
                return null;
            }
        }

        /// <summary>Whether another request may be made. The answer to the last one can take it below nothing: how long an answer is shows only once it is read.</summary>
        internal bool Another => Interlocked.Read(ref _bytes) > 0 && Interlocked.Read(ref _ms) > 0 && (_pass == null || _pass.Another);

        private void Took(long bytes, long ms)
        {
            Interlocked.Add(ref _bytes, -Math.Max(LeastOfARequest, bytes));
            Interlocked.Add(ref _ms, -ms);
            _pass?.Took(bytes, ms);
        }

        /// <summary>
        /// A server was asked for a vault's history. All it sent counts, whether it was of use or not: it can be long, and that server is not
        /// asked for it again soon. It counts for the whole pass, not in the vault's part of it: that is for what is then read, and a vault
        /// whose history took long would get none of it.
        /// </summary>
        internal void TookAHistory(long bytes, long ms) => (_pass ?? this).Took(bytes, ms);

        /// <summary>Servers were asked for the balance of the vault.</summary>
        internal void TookABalance(long ms) => Took(0, ms);

        /// <summary>The pass has ended. What was started in it and goes on after it reads on allowances of its own.</summary>
        internal volatile bool Over;

        /// <summary>
        /// Puts a question to a server, or several over one connection, and counts it. An answer of no use counts as a request, however long it was: what one
        /// server sends in place of an answer does not use up what the others are asked with.
        /// </summary>
        internal static async Task<(bool Ok, T Value)> AskAsync<T>(LookupAllowance? allowance, ClientSettings server, Func<Client, Task<T>> question)
        {
            var (bytes, from) = (0, Environment.TickCount64);
            var answer = await ElectrumServerPool.AttemptAsync(server, async c =>
            {
                var value = await question(c);
                bytes = c.UsefulBytes;
                return value;
            }).ConfigureAwait(false);
            allowance?.Took(bytes, Environment.TickCount64 - from);
            return answer;
        }
    }
}
