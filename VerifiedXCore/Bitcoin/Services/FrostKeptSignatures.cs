using NBitcoin;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Bitcoin.Models;

namespace VerifiedXCore.Bitcoin.Services
{
    /// <summary>
    /// Finished input signatures passed between the leaders of one transaction through its key's holders. Finished
    /// signatures lived only in the leading node's memory, so another leader, or the same node after a restart, signed
    /// every input again, and a transaction with many inputs could need more runs than it had time for. Now a leader adds
    /// the inputs it holds signed to each start (<see cref="FrostSigningStartRequest.KeptSignatures"/>), a holder keeps those
    /// that sign their input of the transaction it has just authorized and answers with the ones it holds, and a leader
    /// keeps the answered ones that sign their input. Nothing is trusted by its source: a signature is kept only when it
    /// signs that input over its own coin (the check <c>BtcWithdrawalSigner.ValidlySigned</c> makes of a signed copy), and
    /// it is checked again on its input before it is used. A missing or wrong one only means the input is signed again.
    /// Node-local.
    /// </summary>
    public static class FrostKeptSignatures
    {
        /// <summary>
        /// The shape a holder's start answer is held to: one kept signature per input of the largest transaction a start
        /// names (<see cref="VerifiedXCore.Utilities.ListSize.TransactionInputs"/>), each a small object.
        /// </summary>
        public static readonly VerifiedXCore.Utilities.JsonShape StartAnswerShape = new(MaxDepth: 8,
            MaxItems: VerifiedXCore.Utilities.BoundedJson.TransactionInputItems + 16, MaxContainers: VerifiedXCore.Utilities.BoundedJson.TransactionInputItems + 16,
            MaxStringBytes: 64 * 1024, ObjectRoot: true);

        /// <summary>The unsigned transaction and the coins it spends, in input order, or null when they do not fit together.</summary>
        public static (Transaction Tx, TxOut[] Spent)? Rebuild(string? unsignedTxHex, IReadOnlyList<PinnedWithdrawalCoin>? prevouts)
        {
            if (string.IsNullOrEmpty(unsignedTxHex) || prevouts == null) return null;
            try
            {
                var tx = Transaction.Parse(unsignedTxHex, Globals.BTCNetwork ?? Network.Main); // the bytes read the same on every network
                if (tx.Inputs.Count == 0 || prevouts.Count != tx.Inputs.Count) return null;
                var spent = new TxOut[tx.Inputs.Count];
                for (var i = 0; i < spent.Length; i++)
                {
                    var coin = prevouts[i].ToCoin();
                    if (coin.Outpoint != tx.Inputs[i].PrevOut) return null;
                    spent[i] = coin.TxOut;
                }
                return (tx, spent);
            }
            catch { return null; }
        }

        /// <summary>The BIP341 sighash (key path, default) of every input, hex, as the leader computes it.</summary>
        public static List<string> Sighashes(Transaction tx, TxOut[] spent)
        {
            var precomputed = tx.PrecomputeTransactionData(spent);
            return Enumerable.Range(0, tx.Inputs.Count)
                .Select(i => Convert.ToHexString(tx.GetSignatureHashTaproot(precomputed, new TaprootExecutionData(i) { SigHash = TaprootSigHash.Default }).ToBytes()).ToLowerInvariant())
                .ToList();
        }

        /// <summary>Whether <paramref name="signatureHex"/> signs input <paramref name="input"/> of <paramref name="tx"/> over its own coin.</summary>
        public static bool Signs(Transaction tx, TxOut[] spent, int input, string? signatureHex)
        {
            if (input < 0 || input >= tx.Inputs.Count || signatureHex is not { Length: 128 } || !signatureHex.All(Uri.IsHexDigit)) return false;
            try
            {
                var copy = tx.Clone();
                copy.Inputs[input].WitScript = new WitScript(Op.GetPushOp(VerifiedXCore.Utilities.BoundedDecode.Hex(signatureHex, 64)));
                return copy.CreateValidator(spent).ValidateInput(input).Error == null;
            }
            catch { return false; }
        }

        /// <summary>
        /// Keeps, under <paramref name="groupKey"/>, each of <paramref name="pairs"/> that signs its input of the transaction
        /// over its own coin. <paramref name="pairs"/> is one source's answer: its first pair for an input is the one tried.
        /// Returns how many were kept.
        /// </summary>
        public static int TakeValid(string? groupKey, string? unsignedTxHex, IReadOnlyList<PinnedWithdrawalCoin>? prevouts, IEnumerable<KeptInputSignature>? pairs) =>
            pairs == null ? 0 : TakeValidFromEach(groupKey, unsignedTxHex, prevouts, new[] { pairs });

        /// <summary>
        /// Keeps, under <paramref name="groupKey"/>, a signature for each input of the transaction from the answers of several
        /// holders: each answer's first pair for an input is tried, one answer after another, until one signs the input over
        /// its own coin. A wrong signature from one holder does not hide a right one from another, and the checks are at most
        /// one per answer and input. Returns how many inputs were kept.
        /// </summary>
        public static int TakeValidFromEach(string? groupKey, string? unsignedTxHex, IReadOnlyList<PinnedWithdrawalCoin>? prevouts, IEnumerable<IEnumerable<KeptInputSignature>?>? answers)
        {
            if (answers == null || Rebuild(unsignedTxHex, prevouts) is not { } built) return 0;
            var (tx, spent) = built;
            var candidates = new List<string>?[tx.Inputs.Count];
            foreach (var answer in answers)
            {
                if (answer == null) continue;
                var named = new HashSet<int>();
                foreach (var pair in answer)
                {
                    if (pair == null || pair.InputIndex < 0 || pair.InputIndex >= tx.Inputs.Count || !named.Add(pair.InputIndex)) continue;
                    var list = candidates[pair.InputIndex] ??= new List<string>();
                    if (pair.Signature != null && !list.Contains(pair.Signature, StringComparer.OrdinalIgnoreCase)) list.Add(pair.Signature);
                }
            }
            if (candidates.All(c => c == null)) return 0;
            var sighashes = Sighashes(tx, spent);
            var kept = 0;
            for (var input = 0; input < candidates.Length; input++)
            {
                if (candidates[input] is not { } tried) continue;
                if (FrostSignatureStore.TryGet(groupKey, sighashes[input], out _)) continue; // held already
                var valid = tried.FirstOrDefault(signature => Signs(tx, spent, input, signature));
                if (valid == null) continue;
                FrostSignatureStore.Keep(groupKey, sighashes[input], valid);
                kept++;
            }
            return kept;
        }

        /// <summary>The inputs of the transaction this node holds signed under <paramref name="groupKey"/>, or null when none.</summary>
        public static List<KeptInputSignature>? Held(string? groupKey, string? unsignedTxHex, IReadOnlyList<PinnedWithdrawalCoin>? prevouts)
        {
            if (Rebuild(unsignedTxHex, prevouts) is not { } built) return null;
            var sighashes = Sighashes(built.Tx, built.Spent);
            var held = new List<KeptInputSignature>();
            for (var i = 0; i < sighashes.Count; i++)
                if (FrostSignatureStore.TryGet(groupKey, sighashes[i], out var signature))
                    held.Add(new KeptInputSignature { InputIndex = i, Signature = signature });
            return held.Count > 0 ? held : null;
        }
    }
}
