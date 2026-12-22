namespace VerifiedXCore.Models.SmartContracts
{
    public class TokenDetails
    {
        public string TokenName { get; set; }
        public string TokenTicker { get; set; }
        public decimal StartingSupply { get; set; }
        public decimal CurrentSupply { get; set; }
        public int DecimalPlaces { get; set; }
        public bool IsPaused { get; set; }
        public bool TokenBurnable { get; set; }
        public bool TokenVoting { get; set; }
        public bool TokenMintable { get; set; }
        public string ContractOwner { get; set; }
        public List<string>? AddressBlackList { get; set; }
        public List<TokenVoteTopic> TokenTopicList { get; set; }

        public static TokenDetails CreateTokenDetails(TokenFeature tokenFeature, SmartContractMain scMain)
        {
            TokenDetails tokenDetails = new TokenDetails {
                TokenName = tokenFeature.TokenName,
                TokenTicker = tokenFeature.TokenTicker,
                StartingSupply = tokenFeature.TokenSupply,
                CurrentSupply = tokenFeature.TokenSupply,
                IsPaused = false,
                ContractOwner = scMain.MinterAddress,
                DecimalPlaces = tokenFeature.TokenDecimalPlaces,
                TokenBurnable = tokenFeature.TokenBurnable,
                TokenMintable = tokenFeature.TokenMintable,
                TokenVoting = tokenFeature.TokenVoting,
            };

            return tokenDetails;
        }

        /// <summary>
        /// Cuts the name and ticker to the lengths a token deploy may declare, as a block at <paramref name="height"/> writes
        /// them into the contract's state row, from Globals.ContractTextBoundHeight. Both are for display: no rule judges by the
        /// row's, and a holder's entry copies them at the same lengths (TokenAccount.CreateTokenAccount).
        /// </summary>
        public void BoundText(long height)
        {
            if (height < Globals.ContractTextBoundHeight) return;
            TokenName = TokenAccount.Cut(TokenName, VerifiedXCore.Services.LedgerIntegrityRules.MaxTokenNameLength);
            TokenTicker = TokenAccount.Cut(TokenTicker, VerifiedXCore.Services.LedgerIntegrityRules.MaxTokenTickerLength);
        }
    }
}
