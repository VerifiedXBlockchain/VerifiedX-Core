using System.IO.Compression;
using System.Text;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Bitcoin.FROST
{
    /// <summary>
    /// Which of some group keys the contracts on chain name, found in the text of their code. None of it is run, so a vault whose code fails
    /// at the moment, or costs more to run than this node's own reads may (<see cref="VaultKeyDirectory"/> then knows no key of it), names its
    /// key all the same: a vault's code holds the key, and the deposit address made from it, as they are.
    /// The contracts are gone over in the order they were made, a step at a time (<see cref="Step"/>).
    /// </summary>
    internal sealed class KeysNamedOnChain
    {
        /// <summary>
        /// The most keys taken as named by one contract, the first in its text. A vault names one, its own; no contract keeps a great many shares.
        /// </summary>
        internal const int MostOfOneContract = 8;

        /// <summary>The keys looked for (<see cref="FrostKeyShareBinding.NormalizeKey"/>), by each text that names one: the key, or its deposit address.</summary>
        private readonly Dictionary<string, string> _keyOf = new(StringComparer.Ordinal);
        private readonly HashSet<string> _named = new(StringComparer.Ordinal);
        private readonly int _shortest, _longest;
        private long _readThrough;

        public KeysNamedOnChain(IEnumerable<string> groupKeys)
        {
            foreach (var key in groupKeys.Select(FrostKeyShareBinding.NormalizeKey).Where(k => k.Length > 0))
            {
                _keyOf[key] = key;
                if (FrostDkgAttestation.DeriveTaprootAddress(key, FrostDkgAttestation.ConsensusNetwork) is { } address) _keyOf[address.ToLowerInvariant()] = key;
            }
            if (_keyOf.Count > 0) (_shortest, _longest) = (_keyOf.Keys.Min(k => k.Length), _keyOf.Keys.Max(k => k.Length) + "0x02".Length);
        }

        /// <summary>Whether <paramref name="groupKey"/> was looked for and is named by none of the contracts read.</summary>
        public bool NamedByNone(string groupKey) =>
            FrostKeyShareBinding.NormalizeKey(groupKey) is var key && _keyOf.ContainsKey(key) && !_named.Contains(key);

        /// <summary>
        /// Reads on for <see cref="VaultKeyDirectory.StepMs"/>, one contract at least. True once there are no more. A fault of this node
        /// (its disk, its memory) is thrown on.
        /// </summary>
        public bool Step()
        {
            var share = new VBTCChainView.PassShare(VaultKeyDirectory.StepMs);
            foreach (var contract in SmartContractStateTrei.HeadersAfter(_readThrough))
            {
                if (DbBackgroundWork.CloseRequested || !share.Another()) return false;
                Read(contract.ContractData);
                _readThrough = contract.Id;
            }
            return true;
        }

        /// <summary>Notes the keys a contract's text names, unpacking it bit by bit: it can be made to unpack to a great deal.</summary>
        private void Read(string? body)
        {
            if (string.IsNullOrEmpty(body)) return;
            var named = new HashSet<string>(StringComparer.Ordinal);
            var (word, length) = (new char[_longest], 0);
            void EndOfWord()
            {
                if (length >= _shortest && length <= _longest && _keyOf.TryGetValue(FrostKeyShareBinding.NormalizeKey(new string(word, 0, length)), out var key)) named.Add(key);
                length = 0;
            }
            try
            {
                using var text = new StreamReader(new GZipStream(new MemoryStream(Convert.FromBase64String(body)), CompressionMode.Decompress), Encoding.Unicode, detectEncodingFromByteOrderMarks: false);
                var some = new char[16 * 1024];
                for (int left = SmartContractUtility.MaxDecompressedContractBytes / sizeof(char), read; left > 0 && named.Count < MostOfOneContract && (read = text.Read(some)) > 0; left -= read)
                    for (var i = 0; i < read && named.Count < MostOfOneContract; i++)
                        if (some[i] is (>= '0' and <= '9') or (>= 'a' and <= 'z') or (>= 'A' and <= 'Z')) { if (length < _longest) word[length] = some[i]; length++; }
                        else EndOfWord();
                if (named.Count < MostOfOneContract) EndOfWord();
            }
            catch (Exception ex) when (ex is FormatException or InvalidDataException) { } // not packed as code is: no node can run it
            _named.UnionWith(named);
        }
    }
}
