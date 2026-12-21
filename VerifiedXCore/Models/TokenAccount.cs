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
        /// large to write on every node. The token's own contract keeps its full name.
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

        private static string Cut(string text, int length) => text != null && text.Length > length ? text.Substring(0, length) : text;
    }
}
