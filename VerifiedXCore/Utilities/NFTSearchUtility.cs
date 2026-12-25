using VerifiedXCore.Models;
using VerifiedXCore.Models.SmartContracts;

namespace VerifiedXCore.Utilities
{
    public class NFTSearchUtility
    {
        /// <summary>
        /// The wallet's copies that match <paramref name="searchParam"/>: one whose id holds it, else those whose name or
        /// description holds it (names first), else those that hold any of its words; each contract once, where it matched first.
        /// The copies are read one at a time and summaries of the matches are returned (SmartContractData.Summary): the list routes
        /// read the rest from the state.
        /// </summary>
        public static async Task<List<SmartContractMain>> Search(string searchParam, bool isMinted = false)
        {
            var search = searchParam.ToLower();
            var words = search.Split(" ").ToList();
            SmartContractMain? specificNFT = null;
            var byName = new List<SmartContractMain>();
            var byDescription = new List<SmartContractMain>();
            var byWord = words.Select(_ => (Name: new List<SmartContractMain>(), Description: new List<SmartContractMain>())).ToList();

            foreach (var sc in SmartContractMain.SmartContractData.GetSCs().FindAll())
            {
                if (sc.Features != null && sc.Features.Where(y => y != null && (y.FeatureName == FeatureName.Tokenization || y.FeatureName == FeatureName.TokenizationV2)).Any())
                    continue;
                if (isMinted && !(sc.IsMinter == true && sc.Features != null && sc.Features.Any(y => y != null && y.FeatureName == FeatureName.Evolving)))
                    continue;

                var summary = SmartContractMain.SmartContractData.Summary(sc);
                if (specificNFT == null && (sc.SmartContractUID ?? "").ToLower().Contains(search))
                    specificNFT = summary;
                var name = (sc.Name ?? "").ToLower();
                var description = (sc.Description ?? "").ToLower();
                if (name.Contains(search)) byName.Add(summary);
                if (description.Contains(search)) byDescription.Add(summary);
                for (var i = 0; i < words.Count; i++)
                {
                    if (name.Contains(words[i])) byWord[i].Name.Add(summary);
                    if (description.Contains(words[i])) byWord[i].Description.Add(summary);
                }
            }

            if (specificNFT != null)
                return new List<SmartContractMain> { specificNFT };
            if (byName.Count + byDescription.Count > 0)
                return byName.Concat(byDescription).DistinctBy(sc => sc.SmartContractUID).ToList();
            return byWord.SelectMany(w => w.Name.Concat(w.Description)).DistinctBy(sc => sc.SmartContractUID).ToList();
        }
    }
}
