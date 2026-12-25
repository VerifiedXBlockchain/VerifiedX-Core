namespace VerifiedXCore.Models.SmartContracts
{
    /// <summary>
    /// Fits a contract read from its code into an entry of a wallet's list, which gives a page of them in one answer. Code can compute
    /// texts far longer than itself, so what bounds the answer is what an entry gives, not what the code took to send. An entry within
    /// <see cref="MaxBytes"/> is given as it was read. In one past it the texts are cut: it keeps its fields, and says that its texts are
    /// not whole (SmartContractMain.TextsOnChain). The contract's own route gives them whole.
    /// </summary>
    internal sealed class ContractListEntry
    {
        /// <summary>
        /// The most the texts of an entry take, in bytes as the answer writes them, with the fields of its features. Code the node writes
        /// holds its texts as they are, and what a transaction can carry of them is within this: the most is a vault's, whose proof and
        /// holders take about 750 for each holder and fill the largest transaction (Globals.MaxVbtcVaultTxSizeBytes) at some 320,000.
        /// </summary>
        public const int MaxBytes = 400 * 1024;

        /// <summary>The longest a text of an entry past <see cref="MaxBytes"/> is given.</summary>
        public const int CutTextChars = SmartContractMain.SmartContractData.VaultCopyTextChars;

        // The most the answer writes beside the texts of a feature, a state or an asset; of a pair; and of a text in a list.
        private const int RecordBytes = 512;
        private const int PairBytes = 6;
        private const int ListedBytes = 3;

        private readonly bool _cut;
        private int _left = MaxBytes;
        private bool _over; // only where nothing is cut: the entry is past its limit

        private ContractListEntry(bool cut) { _cut = cut; }

        /// <summary>Cuts the texts of <paramref name="contract"/>, fresh from its read, if they are more than an entry gives. Not its id: the list takes that from the chain.</summary>
        public static void Fit(SmartContractMain contract)
        {
            var asRead = new ContractListEntry(cut: false);
            asRead.GoOver(contract);
            if (asRead._over)
            {
                new ContractListEntry(cut: true).GoOver(contract);
                contract.TextsOnChain = true;
            }
            // A feature of no states, as some code gives or as the cut can leave, is left out: the desktop wallet takes the first of
            // each such feature's states, and where one has none it drops the whole list.
            contract.Features?.RemoveAll(feature => feature?.FeatureFeatures is List<EvolvingFeature> { Count: 0 });
        }

        private void GoOver(SmartContractMain contract)
        {
            contract.Name = Text(contract.Name)!;
            contract.Description = Text(contract.Description)!;
            contract.MinterName = Text(contract.MinterName)!;
            contract.MinterAddress = Text(contract.MinterAddress)!;
            Asset(contract.SmartContractAsset);
            // Before the properties, which can be many: a wallet tells by its features what a contract is.
            contract.Features = Records(contract.Features, Feature);
            contract.Properties = Pairs(contract.Properties);
        }

        /// <summary>Every kind of feature a contract's code is read for (SmartContractMain.ReadInMemory).</summary>
        private void Feature(SmartContractFeatures feature)
        {
            switch (feature?.FeatureFeatures)
            {
                case List<EvolvingFeature> states:
                    feature.FeatureFeatures = Records(states, state =>
                    {
                        state.Name = Text(state.Name)!;
                        state.Description = Text(state.Description)!;
                        Asset(state.SmartContractAsset);
                        state.Properties = Pairs(state.Properties);
                    })!;
                    break;
                case List<MultiAssetFeature> assets:
                    feature.FeatureFeatures = Records(assets, asset =>
                    {
                        asset.FileName = Text(asset.FileName)!;
                        asset.AssetAuthorName = Text(asset.AssetAuthorName)!;
                        asset.Location = Text(asset.Location)!;
                        asset.Extension = Text(asset.Extension)!;
                    })!;
                    break;
                case RoyaltyFeature royalty:
                    royalty.RoyaltyPayToAddress = Text(royalty.RoyaltyPayToAddress)!;
                    break;
                case TokenFeature token:
                    token.TokenName = Text(token.TokenName)!;
                    token.TokenTicker = Text(token.TokenTicker)!;
                    token.TokenImageURL = WholeOrNone(token.TokenImageURL);
                    token.TokenImageBase = WholeOrNone(token.TokenImageBase);
                    break;
                case TokenizationFeature v1:
                    v1.AssetName = Text(v1.AssetName)!;
                    v1.AssetTicker = Text(v1.AssetTicker)!;
                    v1.DepositAddress = Text(v1.DepositAddress)!;
                    v1.PublicKeyProofs = Text(v1.PublicKeyProofs)!;
                    v1.ImageBase = WholeOrNone(v1.ImageBase);
                    break;
                case TokenizationV2Feature vault:
                    vault.AssetName = Text(vault.AssetName)!;
                    vault.AssetTicker = Text(vault.AssetTicker)!;
                    vault.DepositAddress = Text(vault.DepositAddress)!;
                    vault.FrostGroupPublicKey = Text(vault.FrostGroupPublicKey)!;
                    vault.CeremonyId = Text(vault.CeremonyId)!;
                    vault.LinkedContractUID = Text(vault.LinkedContractUID);
                    vault.ValidatorAddressesSnapshot = Listed(vault.ValidatorAddressesSnapshot)!;
                    vault.DKGProof = Text(vault.DKGProof)!;
                    vault.ImageBase = WholeOrNone(vault.ImageBase);
                    break;
            }
        }

        private void Asset(SmartContractAsset? asset)
        {
            if (asset == null) return;
            asset.Name = Text(asset.Name)!;
            asset.AssetAuthorName = Text(asset.AssetAuthorName)!;
            asset.Location = Text(asset.Location)!;
            asset.Extension = Text(asset.Extension)!;
        }

        /// <summary>A text to show: past the limit its beginning, or none where nothing is left. One that is short is never cut, so an address is whole or not there.</summary>
        private string? Text(string? text)
        {
            if (_cut) text = TokenAccount.Cut(text!, CutTextChars);
            return Takes(text) ? text : "";
        }

        /// <summary>An image or where one is: of no use cut.</summary>
        private string? WholeOrNone(string? image) => Takes(image) ? image : null;

        private List<T>? Records<T>(List<T>? records, Action<T> each)
        {
            if (records == null || _over) return records;
            var room = _left / RecordBytes;
            if (records.Count > room)
            {
                if (!_cut) { _over = true; return records; }
                records = records.GetRange(0, room);
            }
            _left -= records.Count * RecordBytes;
            foreach (var record in records) each(record);
            return records;
        }

        private List<string>? Listed(List<string>? texts)
        {
            if (texts == null) return null;
            var count = texts.TakeWhile(text => !_over && Takes(text, ListedBytes)).Count();
            return _cut && count < texts.Count ? texts.GetRange(0, count) : texts;
        }

        private Dictionary<string, string>? Pairs(Dictionary<string, string>? pairs)
        {
            if (pairs == null) return null;
            var kept = _cut ? new Dictionary<string, string>(StringComparer.Ordinal) : pairs;
            foreach (var pair in pairs)
            {
                var key = _cut ? TokenAccount.Cut(pair.Key, CutTextChars) : pair.Key;
                if (_over || !Takes(key, PairBytes)) break; // none under a name that is not its own
                var value = Text(pair.Value)!;
                if (_cut) kept.TryAdd(key, value); // one whose cut key is there already is left out
            }
            return kept;
        }

        /// <summary>Counts a text and what is written around it; false where it is left out, which only happens when texts are cut.</summary>
        private bool Takes(string? text, int around = 0)
        {
            if (text == null || _over) return true;
            var left = _left - around;
            for (var i = 0; i < text.Length && left >= 0; i++) left -= Written(text[i]);
            if (left >= 0) { _left = left; return true; }
            _over = !_cut;
            return _over;
        }

        /// <summary>The most bytes a character takes in the answer: a control character is written as six.</summary>
        private static int Written(char c) => c switch
        {
            '"' or '\\' => 2,
            < ' ' or '\u0085' or '\u2028' or '\u2029' => 6,
            < '\u0080' => 1,
            < '\u0800' => 2,
            _ => 3,
        };
    }
}
