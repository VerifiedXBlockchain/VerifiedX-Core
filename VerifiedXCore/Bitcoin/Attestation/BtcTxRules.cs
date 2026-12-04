using NBitcoin;

namespace VerifiedXCore.Bitcoin.Attestation
{
    /// <summary>
    /// Bitcoin Core's rules for a transaction on its own (CheckTransaction): what a light client can judge from the
    /// transaction alone, without the coins it spends. A report proves a transaction is in a buried block; it does not
    /// prove the block valid. Without these rules a block with real proof of work but an invalid transaction could pay
    /// a vault any amount, and a vault's total could pass what a long holds. With them a credit is bounded by money that
    /// can exist. The report verifier (from <see cref="Globals.BtcTxMoneyRangeHeight"/>) and the light client's block
    /// check (<see cref="Net.BtcBlockCheck"/>) both call this, so a node never reports a block the chain would refuse.
    /// </summary>
    public static class BtcTxRules
    {
        /// <summary>Bitcoin's MAX_MONEY in satoshis: 21 million BTC.</summary>
        public const long MaxMoney = 21_000_000L * 100_000_000L;

        /// <summary>Why Bitcoin refuses <paramref name="tx"/> on its own, or null.</summary>
        public static string? Refusal(Transaction tx)
        {
            long total = 0;
            foreach (var output in tx.Outputs)
            {
                var sats = output.Value.Satoshi;
                if (sats < 0) return "an output pays a negative amount";
                if (sats > MaxMoney) return $"an output pays more than {MaxMoney} satoshis";
                total += sats; // both at most MaxMoney: no overflow
                if (total > MaxMoney) return $"the outputs together pay more than {MaxMoney} satoshis";
            }
            if (!tx.IsCoinBase)
            {
                var spent = new HashSet<OutPoint>();
                foreach (var input in tx.Inputs)
                    if (!spent.Add(input.PrevOut)) return "the transaction spends one coin twice";
            }
            return null;
        }
    }
}
