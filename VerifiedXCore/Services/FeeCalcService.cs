using Newtonsoft.Json;
using VerifiedXCore.Models;

namespace VerifiedXCore.Services
{
    public class FeeCalcService
    {
        /// <summary>The fee <see cref="CalculateTXFee(Transaction)"/> gives a transaction of <paramref name="bytes"/>.</summary>
        public static decimal CalculateFeeForBytes(long bytes)
        {
            var fee = (bytes / 1024.0M) * 0.00002M;
            return fee < 0.000003M ? 0.000003M : decimal.Round(fee, 8, MidpointRounding.ToPositiveInfinity);
        }

        public static decimal CalculateTXFee(Transaction tx)
        {
            var txFee = new decimal();
            var baseFeeMultiplier = 0.00002M;
            var kb = 1024.0M;

            var txSize = JsonConvert.SerializeObject(tx).Length;
            
            txFee = (txSize / kb) * baseFeeMultiplier;

            //base fee of 0.000003 must always exist
            if (txFee < 0.000003M)
            {
                txFee = 0.000003M;
            }
            else
            {
                //fees are now capped at 8 decimal places and rounded up at the 8th decimal place
                txFee = decimal.Round(txFee, 8, MidpointRounding.ToPositiveInfinity);
            }
            // From Globals.CanonicalInputHeight written the one way Amount and Fee are accepted (0.00000600 as 0.000006):
            // rounding keeps eight places, trailing zeros included. The same value; below the height as before.
            return LedgerIntegrityRules.SpellForNextBlock(txFee, legacy: txFee);
        }

        /// <summary>
        /// The most an owner can choose as the fee of a token call: thousands of times the smallest one, and what a typing mistake
        /// costs at the worst. A block takes no fee of 1 VFX or more (LedgerIntegrityRules.FeeBelowOneVfx).
        /// </summary>
        public const decimal MostChosenFee = 0.1M;

        /// <summary>
        /// The fee of a transaction this wallet builds, its Fee still 0: the one its owner chose, or without one the smallest
        /// (<see cref="CalculateTXFee(Transaction)"/>). <paramref name="refusal"/> says why the owner cannot choose <paramref name="chosen"/>:
        /// the caller then sends nothing and answers it. Null when it can.
        /// </summary>
        public static decimal CalculateTXFee(Transaction tx, decimal? chosen, out string? refusal)
        {
            var smallest = CalculateTXFee(tx);
            refusal = chosen is { } fee ? ChoiceRefusal(fee, smallest) : null;
            return chosen is { } taken && refusal == null ? LedgerIntegrityRules.CanonicalDecimal(taken) : smallest;
        }

        /// <summary>Why an owner cannot choose <paramref name="fee"/> for a transaction whose smallest fee is <paramref name="smallest"/>; null when it can.</summary>
        public static string? ChoiceRefusal(decimal fee, decimal smallest) =>
            fee < smallest ? $"The fee must be at least {smallest} VFX, the smallest fee for this transaction."
            : fee > MostChosenFee ? $"The fee can be at most {MostChosenFee} VFX."
            : decimal.Round(fee, 8) != fee ? "The fee has at most eight decimal places." : null;

        public static decimal GetFeeMinimum()
        {
            if(Globals.LastBlock.Height > 9999999)
            {
                return 0.000003M;
            }
            else
            {
                return 0.0M;
            }
        }

        public static void CalculateDataFee()
        {
            //calc for data fee
        }
    }
}
