using VerifiedXCore.Models;
using VerifiedXCore.Models.SmartContracts;
using VerifiedXCore.Trillium;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.DST
{
    /// <summary>
    /// The files that the contracts of a shop's listings name, for the loop that fetches the listings' pictures (one of these a loop). The
    /// loop goes on after the request that connected to the shop, and the shop says which contracts it lists: so their code is read in turn
    /// with what requests read, and one whose code could not be read is left alone for a while.
    /// </summary>
    internal sealed class ListingAssets
    {
        /// <summary>How long a contract that could not be read is left alone. (Tests lower it.)</summary>
        internal static int AgainAfterMs = 300_000;

        private const string Caller = "shop";

        private readonly Dictionary<string, List<string>> _files = new(StringComparer.Ordinal);
        private readonly Dictionary<string, long> _failedAt = new(StringComparer.Ordinal);

        /// <summary>The files the contract names, none when it is not on chain or cannot be read now.</summary>
        public async Task<List<string>> OfAsync(string scUID)
        {
            if (_files.TryGetValue(scUID, out var known)) return known;
            if (_failedAt.TryGetValue(scUID, out var at) && Environment.TickCount64 - at < AgainAfterMs) return new List<string>();
            if (SmartContractStateTrei.GetSmartContractHeader(scUID) is not { ContractData: { } code } contract) return new List<string>();
            try
            {
                var files = await NFTAssetFileUtility.GetAssetListFromSmartContract(ContractRequestReads.As(Caller, () => SmartContractMain.ReadStored(contract.SmartContractUID, code)));
                _failedAt.Remove(scUID);
                return _files[scUID] = files;
            }
            catch (Exception ex)
            {
                _failedAt[scUID] = Environment.TickCount64;
                SCLogUtility.Log($"The files of listed contract {scUID} are not known, its code could not be read: {ex.Message}", "ListingAssets.OfAsync()");
                return new List<string>();
            }
        }
    }
}
