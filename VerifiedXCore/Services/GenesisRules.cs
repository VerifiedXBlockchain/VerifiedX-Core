using VerifiedXCore.Data;
using VerifiedXCore.Models;

namespace VerifiedXCore.Services
{
    internal static class GenesisRules
    {
        internal static bool Selected => !string.IsNullOrEmpty(Globals.ExpectedGenesisHash);

        // The first block does not pass through ordinary block or transaction signature checks.
        // Check the header and what it commits to before either selecting or storing the block.
        internal static string? Refusal(Block block)
        {
            if (block.Height != 0 || !Selected) return null;
            if (block.Hash != Globals.ExpectedGenesisHash)
                return $"Wrong genesis hash. Found {block.Hash}.";
            try
            {
                if (block.GetBlockHash() != block.Hash)
                    return "The genesis header does not match its hash.";
                if (block.Transactions == null || block.NumOfTx != block.Transactions.Count
                    || block.Transactions.Any(t => t == null || LedgerIntegrityRules.ContentMatchesHash(t) != null)
                    || block.MerkleRoot != block.MerkleRootOf())
                    return "The genesis transactions do not match the header.";
                return null;
            }
            catch (Exception ex)
            {
                return $"Cannot read the genesis block. {ex.Message}";
            }
        }

        // Only the creator has a local sheet. A peer checks the selected block's hash instead.
        internal static void RequireBalances(Block block, IReadOnlyDictionary<string, decimal> balances)
        {
            if (block.Transactions.Count != balances.Count || block.Transactions.Sum(t => t.Amount) != balances.Values.Sum())
                throw new BlockchainData.BlockNotStoredException(0, "Genesis payments do not match the count and total of the balance sheet.");
        }

        internal static void RequireMatch(Block block)
        {
            if (Refusal(block) is { } why)
                throw new BlockchainData.BlockNotStoredException(block.Height, why);
        }

        // A downloaded database is opened just like an existing one. Check before opening the other
        // stores or migrating a chain reference. Only a new, empty store may still need to download block 0.
        internal static string? StoreRefusal(bool allowEmpty)
        {
            if (!Selected) return null;
            var expected = $"Expected block 0 {Globals.ExpectedGenesisHash}.";
            try
            {
                var blocks = BlockData.GetBlocks();
                var first = blocks.Query().Where(b => b.Height == 0).Limit(2).ToList();
                if (first.Count == 0 && allowEmpty && blocks.LongCount() == 0) return null;
                if (first.Count != 1) return $"{expected} Found {first.Count} blocks at height zero.";
                if (Refusal(first[0]) is { } why) return $"{expected} {why}";
                if (first[0].ChainRefId != StartupService.NetworkChainRef)
                    return $"{expected} The stored chain reference is for another network.";
                return null;
            }
            catch (Exception ex)
            {
                return $"{expected} Cannot read the block store. {ex.Message}";
            }
        }

        internal static bool MayReplay()
        {
            if (StoreRefusal(allowEmpty: false) is not { } why) return true;
            Console.WriteLine($"Cannot restore state. {why}");
            return false;
        }

        internal sealed class WrongChainException : InvalidOperationException
        {
            internal WrongChainException(string why) : base($"Node stopped. {why} Check the network and database folder before restarting.") { }
        }
    }
}
