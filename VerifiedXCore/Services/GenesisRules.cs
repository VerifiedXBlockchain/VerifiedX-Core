using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;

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
                    || !block.HasItsRoot())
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

        /// <summary>What a node that was stopped short had not yet written into its block store.</summary>
        internal static readonly string BlockLog = System.IO.Path.GetFileNameWithoutExtension(DbContext.RSRV_DB_NAME) + "-log.db";

        private static bool NoBlocks() => IsEmpty(DbContext.DB, DbContext.RSRV_BLOCKS);

        private static bool IsEmpty(LiteDB.LiteDatabase db, string collection) =>
            db.GetCollection(collection).Query().Select("$._id").Limit(1).ToList().Count == 0;

        // What the blocks made of the state outlives the block store the same way. Block 0 adds its payments to what is there, so on
        // it the node would count another chain's balances, contracts and bonds as this one's, and judge by its names, votes and burned
        // contracts. Every block is stored before its state is. Asked is every collection the blocks make, as the snapshots list them.
        // The blocks go to the keys, not the keys to the blocks: a log that another node left beside a key file would be written into it. The
        // rebuild clears what the old chain's blocks made and leaves the keys, and what this node signed stays noted beside them. Signed on
        // another chain it has to go: with blocks there the config database is taken at their word, and the node would keep silent.
        internal static string? StateRefusal()
        {
            if (!Selected) return null;
            var file = "the block store";
            try
            {
                if (!NoBlocks()) return null;
                foreach (var (_, db, collection) in StateSnapshotService.Sources)
                {
                    file = DbContext.FileNameOf(db()!);
                    if (!IsEmpty(db()!, collection))
                        return $"{file} holds the state of a chain ({collection}) and there are no blocks it comes from. Expected block 0 {Globals.ExpectedGenesisHash}. "
                            + "Start with a new, empty database folder. Keep this folder: its keys are in it. To go on with them, make a copy of it, "
                            + $"put the block store of a stopped node of this chain in the copy ({DbContext.RSRV_DB_NAME}, with {BlockLog} where there is one) and start the copy once with rebuildstate, "
                            + "which clears the old state. Run only one of the two folders."
                            + (DbContext.ConfigExistedAtOpen && WhyNotThisConfig(out _) is { } config ? $" {config}" : "");
                }
                return null;
            }
            catch (Exception ex)
            {
                return $"Cannot read {file}. {ex.Message}";
            }
        }

        internal const string ConfigChainCollection = "rsrv_config_chain";

        /// <summary>The one row of the config database that says which chain it is used with, by the hash of that chain's block 0.</summary>
        public class ConfigChain
        {
            public int Id { get; set; } = 1;
            public string GenesisHash { get; set; } = "";
        }

        // The config database lies beside the block store and outlives it when only that one is removed. The first start on the
        // selected chain notes the chain in it. One noted for another chain stops the node, and so does one that names none and
        // holds what keeps the node from signing while no block is stored: nothing says it is of this chain. The node changes nothing in it then.
        // Other rows stop nobody: a wallet signs none, and the committee records follow the chain's (CasterMembershipStore.FollowChain).
        internal static string? ConfigRefusal()
        {
            if (!Selected) return null;
            if (WhyNotThisConfig(out var rows) is { } why) return why;
            if (rows == null) return null;
            try { rows.Upsert(new ConfigChain { GenesisHash = Globals.ExpectedGenesisHash }); }
            catch (Exception ex) { ErrorLogUtility.LogError($"Could not note the chain in {DbContext.FileNameOf(DbContext.DB_Config)}; tried again at the next start. {ex.Message}", "GenesisRules.ConfigRefusal()"); }
            return null;
        }

        /// <summary>Why the config database can't be used on the selected chain. It changes nothing in it. <paramref name="toNote"/>: where to note the chain, null when it is noted.</summary>
        private static string? WhyNotThisConfig(out LiteDB.ILiteCollection<ConfigChain>? toNote)
        {
            toNote = null;
            var file = DbContext.FileNameOf(DbContext.DB_Config);
            var move = $"Move {file} out of the database folder.";
            try
            {
                var rows = DbContext.DB_Config.GetCollection<ConfigChain>(ConfigChainCollection);
                if (rows.FindById(1)?.GenesisHash is { Length: > 0 } noted)
                    return noted == Globals.ExpectedGenesisHash ? null
                        : $"{file} is of the chain with block 0 {noted}. Expected block 0 {Globals.ExpectedGenesisHash}. {move}";
                if (NoBlocks() && SigningRecord.SignedIn(DbContext.DB_Config) is { } signed)
                    return $"{file} says what this node signed or may not sign ({signed}), and there are no blocks to say on which chain. It could keep the node from signing on the one with block 0 {Globals.ExpectedGenesisHash}. {move}";
                toNote = rows;
                return null;
            }
            catch (Exception ex)
            {
                return $"Cannot read which chain {file} is of. {ex.Message}";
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
