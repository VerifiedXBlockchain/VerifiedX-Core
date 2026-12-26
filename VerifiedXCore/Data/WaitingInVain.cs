using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Data
{
    /// <summary>
    /// Whether a waiting transaction is refused by every block as the state now stands, whatever its sender holds: it registers a name
    /// or a shop that is taken, completes a sale that is not the one in progress, or is a Recover() whose ten minutes are over. Such a
    /// one takes nothing from what its sender may still send, and fills no limit on what its sender may have waiting: counted, it kept
    /// the sender's others out of the pools until the age limit removed it. It is passed over, not dropped: a block taken back, or a
    /// name given up, can make it good again, and then it counts again. Node-local: no block is judged by it.
    /// </summary>
    internal static class WaitingInVain
    {
        /// <summary>What a waiting registration or sale completion rests on, read from its Data once while it waits: a name, a shop's URL, or a contract and the purchase key.</summary>
        private static readonly WaitingKeys RestsOn = new(static (tx, _) => (tx.TransactionType, ConsensusData.TextOf(tx.Data, "Function")) switch
        {
            (TransactionType.ADNR, "AdnrCreate()") => Named("name", ConsensusData.TextOf(tx.Data, "Name")),
            (TransactionType.ADNR, "BTCAdnrCreate()") => Named("btc name", ConsensusData.TextOf(tx.Data, "Name")),
            (TransactionType.DSTR, "DecShopCreate()") => Named("shop", ConsensusData.TextOf(tx.Data, "DecShop", "DecShopURL")),
            (TransactionType.NFT_SALE, "Sale_Complete()" or "M_Sale_Complete()") => Named("sale", ConsensusData.TextOf(tx.Data, "ContractUID"), ConsensusData.TextOf(tx.Data, "KeySign")),
            _ => null,
        });

        private static string[]? Named(string kind, string? what, string? key = null) => string.IsNullOrEmpty(what) ? null : new[] { kind, what, key ?? "" };

        private sealed record Verdict(bool InVain);
        private static readonly PerTipCache<Verdict> Verdicts = new();

        /// <summary>Whether <see cref="Is"/> reads a transaction of <paramref name="type"/>'s Data: once for each transaction while it waits.</summary>
        internal static bool ReadsData(TransactionType type) =>
            type is TransactionType.RESERVE or TransactionType.ADNR or TransactionType.DSTR or TransactionType.NFT_SALE;

        /// <param name="waiting">A transaction in the pool; it may be passed without its Data.</param>
        /// <param name="whole">Reads it whole (null when it has left the pool).</param>
        internal static bool Is(Transaction waiting, Func<Transaction, Transaction?> whole)
        {
            if (!ReadsData(waiting.TransactionType)) return false;
            if (waiting.TransactionType == TransactionType.RESERVE)
                return SameBlockDebitGuard.IsPastRecover(waiting.Hash, () => whole(waiting));
            if (Verdicts.Get(waiting.Hash, out var readAt) is { } known) return known.InVain;
            var verdict = new Verdict(RestsOn.Of(waiting.Hash, () => whole(waiting)) is { Length: 3 } on && IsRefused(on[0], on[1], on[2], waiting.FromAddress));
            Verdicts.Put(waiting.Hash, verdict, readAt);
            return verdict.InVain;
        }

        /// <summary>As the transaction's own rules read the state (TransactionValidatorService.VerifyTX), for the next block.</summary>
        private static bool IsRefused(string kind, string what, string key, string sender)
        {
            var height = (Globals.LastBlock?.Height ?? 0) + 1;
            switch (kind)
            {
                case "name":
                    if (Adnr.GetAdnr() is not { } names) return false;
                    var (name, legacyName) = (what.ToLower() + ".vfx", what.ToLower() + ".rbx");
                    return names.FindOne(x => x.Name == what || x.Name == name || x.Address == sender) != null
                        || (height >= Globals.LegacyNameReservedHeight && names.FindOne(x => x.Name == legacyName) != null);
                case "btc name":
                    if (BitcoinAdnr.GetBitcoinAdnr() is not { } btcNames) return false;
                    var btcName = what.ToLower() + ".btc";
                    return btcNames.FindOne(x => x.Name == what || x.Name == btcName) != null;
                case "shop":
                    return !DecShop.ValidStateTreiURL(what);
                default:
                    if (SmartContractStateTrei.GetSale(what) is not { } sale) return height >= Globals.SaleCompleteContractRulesHeight;
                    return sale.Buyer != sender
                        || (height >= Globals.SaleListingKeyHeight && sale.Key != null && !string.Equals(sale.Key, key, StringComparison.Ordinal));
            }
        }
    }
}
