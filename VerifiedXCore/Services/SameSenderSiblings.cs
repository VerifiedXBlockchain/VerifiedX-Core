using System.Numerics;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Services
{
    /// <summary>
    /// Block validation judges a contract Transfer() or Burn(), and a vBTC transfer, against the same sender's other
    /// transactions in the block (those with another hash). This holds what those checks read from a sender's
    /// transactions, worked out in one pass over them the first time a check asks, so each check is a lookup and not a
    /// walk over every other transaction of the sender: the work for a block grows with its size, not with the square of
    /// one sender's transactions. The answers are the ones the walk gives, for every block; from
    /// Globals.VaultBlockTotalExactHeight a vault's total is the exact sum also where the walk's addition rounded.
    /// </summary>
    internal sealed class SameSenderSiblings
    {
        private readonly IEnumerable<Transaction> _transactions;
        private readonly Func<Transaction, List<(string ScUid, decimal Amount)>> _vbtcOutflowsOf;
        private readonly TransactionUtility.ScDataOnce _calls;
        private readonly bool _exactTotals;
        private Dictionary<ValueTuple<string?>, List<Transaction>>? _bySender;
        private readonly Dictionary<ValueTuple<string?>, SenderCalls> _callsOf = new();
        private readonly Dictionary<ValueTuple<string?>, Dictionary<string, VaultDraws>> _drawsOf = new();

        /// <summary>
        /// The work done for the checks so far: each transaction read for its contract call, and each outflow added to a
        /// total one by one (a total taken from the kept sums adds none).
        /// </summary>
        internal long Walked { get; private set; }

        /// <param name="blockTransactions">The block's transactions, in the block's order.</param>
        /// <param name="vbtcOutflowsOf">A vBTC transfer's outflows as the block reads them (VBTCService.GetVbtcV2TransferOutflows at the block's height).</param>
        /// <param name="calls">The block's kept readings of each transaction's contract call.</param>
        /// <param name="exactTotals">Whether the block is at or above Globals.VaultBlockTotalExactHeight.</param>
        public SameSenderSiblings(IEnumerable<Transaction> blockTransactions, Func<Transaction, List<(string ScUid, decimal Amount)>> vbtcOutflowsOf, TransactionUtility.ScDataOnce calls, bool exactTotals)
        {
            _exactTotals = exactTotals;
            _transactions = blockTransactions;
            _vbtcOutflowsOf = vbtcOutflowsOf;
            _calls = calls;
        }

        private List<Transaction>? Of(string? sender)
        {
            if (_bySender == null)
            {
                var bySender = new Dictionary<ValueTuple<string?>, List<Transaction>>();
                foreach (var tx in _transactions)
                {
                    if (!bySender.TryGetValue(ValueTuple.Create(tx.FromAddress), out var theirs))
                        bySender[ValueTuple.Create(tx.FromAddress)] = theirs = new List<Transaction>();
                    theirs.Add(tx);
                }
                _bySender = bySender;
            }
            return _bySender.TryGetValue(ValueTuple.Create(sender), out var known) ? known : null;
        }

        // ── Contract Transfer() / Burn() ────────────────────────────────────────────────────────────────────────────

        private sealed class SenderCalls
        {
            /// <summary>Per contract UID a call list names (null when it names none): how many of the sender's transactions, in all and per hash.</summary>
            public readonly Dictionary<ValueTuple<string?>, int> OnContract = new();
            public readonly Dictionary<(string? Uid, string? Hash), int> OnContractByHash = new();
            /// <summary>Transactions whose call list could not be read: the walk stops on one, and the block is refused.</summary>
            public int Unreadable;
            public readonly Dictionary<ValueTuple<string?>, int> UnreadableByHash = new();
        }

        private static bool IsContractType(TransactionType type) =>
            type == TransactionType.NFT_TX || type == TransactionType.NFT_BURN || type == TransactionType.NFT_MINT
            || type == TransactionType.TKNZ_TX || type == TransactionType.TKNZ_BURN || type == TransactionType.TKNZ_MINT
            || type == TransactionType.SC_TX || type == TransactionType.SC_BURN || type == TransactionType.SC_MINT;

        /// <summary>
        /// Whether a Transfer() or Burn() on <paramref name="scUID"/> shares the block with another transaction of its
        /// sender (one with another hash) that is a contract transaction whose Data is a call list naming a function on
        /// the same contract. Each transaction's call, and whether its Function is blank, is read once for the block.
        /// </summary>
        public bool OtherCallOnContract(Transaction tx, string? scUID)
        {
            if (!_callsOf.TryGetValue(ValueTuple.Create(tx.FromAddress), out var calls))
            {
                calls = new SenderCalls();
                foreach (var otx in Of(tx.FromAddress) ?? new List<Transaction>())
                {
                    Walked++;
                    if (!IsContractType(otx.TransactionType) || otx.Data == null)
                        continue;
                    try
                    {
                        var info = _calls.Info(otx);
                        if (!info.Item2 || info.Item5 == null)
                            continue;
                        var call = info.Item5[0];
                        var function = (string?)call["Function"];
                        var uid = (string?)call["ContractUID"];
                        if (string.IsNullOrWhiteSpace(function))
                            continue;
                        calls.OnContract[ValueTuple.Create(uid)] = (calls.OnContract.TryGetValue(ValueTuple.Create(uid), out var n) ? n : 0) + 1;
                        calls.OnContractByHash[(uid, otx.Hash)] = (calls.OnContractByHash.TryGetValue((uid, otx.Hash), out var m) ? m : 0) + 1;
                    }
                    catch
                    {
                        calls.Unreadable++;
                        calls.UnreadableByHash[ValueTuple.Create(otx.Hash)] = (calls.UnreadableByHash.TryGetValue(ValueTuple.Create(otx.Hash), out var u) ? u : 0) + 1;
                    }
                }
                _callsOf[ValueTuple.Create(tx.FromAddress)] = calls;
            }

            if (calls.Unreadable > (calls.UnreadableByHash.TryGetValue(ValueTuple.Create(tx.Hash), out var ownUnreadable) ? ownUnreadable : 0))
                return true;
            if (!calls.OnContract.TryGetValue(ValueTuple.Create(scUID), out var onContract))
                return false;
            return onContract > (calls.OnContractByHash.TryGetValue((scUID, tx.Hash), out var own) ? own : 0);
        }

        // ── vBTC transfers ──────────────────────────────────────────────────────────────────────────────────────────

        private sealed class VaultDraws
        {
            /// <summary>The sender's outflows on the vault, in the block's order.</summary>
            public readonly List<(string? Hash, decimal Amount)> Entries = new();
            /// <summary>Their exact sum, in units of 10^-28.</summary>
            public BigInteger Total;
            /// <summary>The most decimal places any of them is written with.</summary>
            public int MaxScale;
            public readonly Dictionary<ValueTuple<string?>, (BigInteger Total, int Count)> ByHash = new();
        }

        /// <summary>
        /// What one outflow of a vBTC transfer and the same sender's other transfers in the block (those with another
        /// hash) draw on a vault together.
        /// </summary>
        internal readonly struct VaultTotal
        {
            private readonly BigInteger _exact;
            private readonly decimal _added;

            /// <summary>Whether the total was worked out from the kept sums; otherwise it was added up entry by entry.</summary>
            public bool FromKeptSums { get; }
            /// <summary>Whether another transfer of the sender in the block draws on the vault.</summary>
            public bool OthersDraw { get; }

            internal VaultTotal(bool othersDraw, BigInteger exact) { OthersDraw = othersDraw; FromKeptSums = true; _exact = exact; _added = 0M; }
            internal VaultTotal(bool othersDraw, decimal added) { OthersDraw = othersDraw; FromKeptSums = false; _exact = default; _added = added; }

            /// <summary>Whether the total is above <paramref name="balance"/>.</summary>
            public bool Exceeds(decimal balance) => FromKeptSums ? _exact > Units(balance, out _) : _added > balance;
        }

        private static readonly BigInteger[] PowerOfTen = Enumerable.Range(0, 29).Select(i => BigInteger.Pow(10, i)).ToArray();
        /// <summary>Per count of decimal places: the first value, in units of 10^-28, a decimal written with that many places cannot hold.</summary>
        private static readonly BigInteger[] FirstUnheld = Enumerable.Range(0, 29).Select(i => BigInteger.Pow(2, 96) * BigInteger.Pow(10, 28 - i)).ToArray();

        private static readonly BigInteger LargestDecimal = Units(decimal.MaxValue, out _);

        /// <summary>A decimal's exact value in units of 10^-28, and the count of decimal places it is written with.</summary>
        private static BigInteger Units(decimal value, out int scale)
        {
            Span<int> bits = stackalloc int[4];
            decimal.GetBits(value, bits);
            scale = (bits[3] >> 16) & 0xFF;
            var units = (((BigInteger)(uint)bits[2] << 64) | ((BigInteger)(uint)bits[1] << 32) | (uint)bits[0]) * PowerOfTen[28 - scale];
            return bits[3] < 0 ? -units : units;
        }

        /// <summary>
        /// The total block validation compares with the sender's balance on <paramref name="scUid"/> for one outflow of
        /// <paramref name="tx"/>: <paramref name="amount"/>, plus every outflow on that vault of the sender's other
        /// transfers in the block, added in the block's order.
        /// <para>
        /// Outflows are positive. While the exact total fits a decimal written with the most decimal places any of its
        /// terms has, every sum on the way to it fits too, so adding the terms one by one neither rounds nor overflows and
        /// gives exactly the kept sum less the transfer's own part: that is used. A total that does not fit (an amount
        /// with more decimal places or more digits than any balance has) is, below Globals.VaultBlockTotalExactHeight,
        /// added up one by one as written, rounding and overflowing (OverflowException) exactly as that addition does.
        /// From that height it is the exact sum too, and one above the largest decimal is refused as the overflow was.
        /// </para>
        /// </summary>
        public VaultTotal OnVault(Transaction tx, string scUid, decimal amount)
        {
            if (!_drawsOf.TryGetValue(ValueTuple.Create(tx.FromAddress), out var draws))
            {
                draws = new Dictionary<string, VaultDraws>(StringComparer.Ordinal);
                foreach (var otx in Of(tx.FromAddress) ?? new List<Transaction>())
                {
                    if (otx.TransactionType != TransactionType.VBTC_V2_TRANSFER)
                        continue;
                    foreach (var (uid, drawn) in _vbtcOutflowsOf(otx))
                    {
                        if (!draws.TryGetValue(uid, out var onVault))
                            draws[uid] = onVault = new VaultDraws();
                        var units = Units(drawn, out var places);
                        onVault.Entries.Add((otx.Hash, drawn));
                        onVault.Total += units;
                        onVault.MaxScale = Math.Max(onVault.MaxScale, places);
                        onVault.ByHash.TryGetValue(ValueTuple.Create(otx.Hash), out var sameHash);
                        onVault.ByHash[ValueTuple.Create(otx.Hash)] = (sameHash.Total + units, sameHash.Count + 1);
                    }
                }
                _drawsOf[ValueTuple.Create(tx.FromAddress)] = draws;
            }

            var amountUnits = Units(amount, out var amountPlaces);
            if (!draws.TryGetValue(scUid, out var vault))
                return new VaultTotal(false, amountUnits);

            vault.ByHash.TryGetValue(ValueTuple.Create(tx.Hash), out var own);
            var othersDraw = vault.Entries.Count > own.Count;
            var exact = amountUnits + vault.Total - own.Total;
            if (amount > 0M && exact < FirstUnheld[Math.Max(amountPlaces, vault.MaxScale)])
                return new VaultTotal(othersDraw, exact);
            if (_exactTotals)
                return exact > LargestDecimal ? throw new OverflowException() : new VaultTotal(othersDraw, exact);

            decimal added = amount;
            foreach (var (hash, drawn) in vault.Entries)
            {
                Walked++;
                if (hash != tx.Hash)
                    added += drawn;
            }
            return new VaultTotal(othersDraw, added);
        }
    }
}
