namespace VerifiedXCore.Models
{
    public class TokenAccount
    {
        public string SmartContractUID { get; set; }
        public string TokenName { get; set; }
        public string TokenTicker { get; set; }
        public decimal Balance { get; set; }
        public decimal LockedBalance { get; set; }
        public int DecimalPlaces { get; set; }

        /// <summary>
        /// A holder's entry for a token, as a block at <paramref name="height"/> writes it into the holder's account row. From
        /// Globals.TokenEntryBoundHeight its name and ticker are cut to the lengths a token deploy may declare
        /// (LedgerIntegrityRules.MaxTokenNameLength, MaxTokenTickerLength): a token deployed before those limits may have a
        /// name of any length, and each holder's row carries a copy, so a few such tokens sent to one address made its row too
        /// large to write on every node. The token's own contract row is held to the same lengths from
        /// Globals.ContractTextBoundHeight (SmartContracts.TokenDetails.BoundText).
        /// </summary>
        public static TokenAccount CreateTokenAccount(string scUID, string tokenName, string tokenTicker, decimal balance, int decimalPlaces, long height)
        {
            var bound = height >= Globals.TokenEntryBoundHeight;
            TokenAccount tokenAccount = new TokenAccount { 
                SmartContractUID = scUID,
                TokenName = bound ? Cut(tokenName, VerifiedXCore.Services.LedgerIntegrityRules.MaxTokenNameLength) : tokenName,
                Balance = balance,
                LockedBalance = 0.0M,
                TokenTicker = bound ? Cut(tokenTicker, VerifiedXCore.Services.LedgerIntegrityRules.MaxTokenTickerLength) : tokenTicker,
                DecimalPlaces = decimalPlaces
            };

            return tokenAccount;
        }

        /// <summary>The first <paramref name="length"/> UTF-16 code units of <paramref name="text"/>, one fewer where the cut would split a character in two.</summary>
        internal static string Cut(string text, int length)
        {
            if (text == null || text.Length <= length) return text;
            if (length > 0 && char.IsHighSurrogate(text[length - 1]) && char.IsLowSurrogate(text[length]))
                length--;
            return text.Substring(0, length);
        }
    }
}
