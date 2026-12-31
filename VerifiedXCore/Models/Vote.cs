using Newtonsoft.Json;
using VerifiedXCore.Data;
using VerifiedXCore.EllipticCurve;
using VerifiedXCore.P2P;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using System.Globalization;
using System.Numerics;

namespace VerifiedXCore.Models
{
    public class Vote
    {
        #region Variables
        public int Id { get; set; }
        public string TopicUID { get; set; }
        public string Address { get; set; }
        public VoteType VoteType { get; set; }
        public string TransactionHash { get; set; }
        public long BlockHeight { get; set; }

        public class VoteCreate
        {
            public string TopicUID { get; set; }
            public VoteType VoteType { get; set; }
        }

        #endregion

        #region Get Votes DB
        public static LiteDB.ILiteCollection<Vote>? GetVotes()
        {
            try
            {
                var votes = DbContext.DB_Vote.GetCollection<Vote>(DbContext.RSRV_VOTE);
                return votes;
            }
            catch (Exception ex)
            {                
                ErrorLogUtility.LogError(ex.ToString(), "Vote.GetVotes()");
                return null;
            }

        }

        #endregion

        #region Votes By Voter
        /// <summary>Letters and digits only, 200 at most, as every address is that a transaction can come from. (The last of it keeps out a text that ends in a line break, which $ alone lets pass.)</summary>
        private const string PlainAddress = "^[0-9A-Za-z]{1,200}(?![^0-9A-Za-z])$";
        /// <summary>
        /// The index on <see cref="Address"/>. A text that is no plain address shares the key '' with all others like it: LiteDB refuses a key
        /// over 1,023 bytes, and the vote's write with it, and how other characters sort depends on the machine (half a character is kept as
        /// another text, so it would stand in the wrong place). A changed expression needs a new name: under this one LiteDB keeps the index it has.
        /// </summary>
        internal const string VoterIndexExpression = "IIF(IS_MATCH($.Address, '" + PlainAddress + "'), $.Address, '')";
        internal const string VoterIndexName = "VoterPlain";

        /// <summary>Indexes the store wherever its database is opened, over the votes it already holds.</summary>
        internal static void EnsureIndexes(LiteDB.LiteDatabase db)
        {
            try { db.GetCollection(DbContext.RSRV_VOTE).EnsureIndex(VoterIndexName, LiteDB.BsonExpression.Create(VoterIndexExpression)); }
            catch (Exception ex) { ErrorLogUtility.LogError($"Voter index: {ex.Message}", "Vote.EnsureIndexes()"); }
        }

        /// <summary>
        /// The votes to look through for one of <paramref name="address"/>. Looked for <paramref name="exactly"/>, they are under its own key.
        /// Otherwise the database can take another spelling for the same, and those are under the address or under ''. The look-up's own condition
        /// decides which of them it is, so the answer is that of a read of all votes, also on a node that could not make the index.
        /// </summary>
        private static LiteDB.ILiteQueryable<Vote> ByVoter(LiteDB.ILiteCollection<Vote> votes, string? address, bool exactly)
        {
            var plain = address != null && System.Text.RegularExpressions.Regex.IsMatch(address, PlainAddress);
            return votes.Query().Where(DbQuery.In(VoterIndexExpression, exactly ? new LiteDB.BsonValue[] { plain ? address : "" } : new LiteDB.BsonValue[] { address, "" }));
        }

        #endregion

        #region Get Specific Topic Votes
        public static IEnumerable<Vote>? GetSpecificTopicVotes(string tUID)
        {
            var votes = GetVotes();
            if (votes != null)
            {
                var voteList = votes.Query().Where(x => x.TopicUID == tUID).ToEnumerable();
                if (voteList.Count() > 0)
                {
                    return voteList;
                }
            }
            return null;
        }
        #endregion

        #region Get Specific Address Votes
        public static IEnumerable<Vote>? GetSpecificAddressVotes(string address)
        {
            var votes = GetVotes();
            if (votes != null)
            {
                var voteList = votes.Query().Where(x => x.Address == address).ToEnumerable();
                if (voteList.Count() > 0)
                {
                    return voteList;
                }
            }
            return null;
        }
        #endregion

        #region Get Specific Address Vote For Topic - Returns Vote
        public static Vote? GetSpecificAddressVoteOnTopic(string address, string topicUID)
        {
            var votes = GetVotes();
            if (votes != null)
            {
                var vote = votes.Query().Where(x => x.Address == address && x.TopicUID == topicUID).FirstOrDefault();
                if (vote != null)
                {
                    return vote;
                }
            }
            return null;
        }
        #endregion

        /// <summary>
        /// Whether a VOTE whose Data names <paramref name="function"/> is counted in the block at <paramref name="height"/>: any below
        /// Globals.VoteIsTopicVoteHeight, a TopicVote() from it. The check of a transaction and the apply both ask here.
        /// </summary>
        internal static bool Counts(string? function, long height) => height < Globals.VoteIsTopicVoteHeight || function == "TopicVote()";

        #region Get Specific Address Vote For Topic - Returns bool
        /// <summary>
        /// Whether <paramref name="address"/> has voted on the topic, as the block at <paramref name="height"/> asks. The database gives the rows its own
        /// comparison finds; from Globals.VoteIsTopicVoteHeight one with exactly this address counts.
        /// </summary>
        public static bool CheckSpecificAddressVoteOnTopic(string address, string topicUID, long height)
        {
            var votes = GetVotes();
            if (votes == null) return false;
            var exactly = height >= Globals.VoteIsTopicVoteHeight;
            var alike = ByVoter(votes, address, exactly).Where(x => x.Address == address && x.TopicUID == topicUID);
            return exactly ? alike.ToEnumerable().Any(x => x.Address == address) : alike.FirstOrDefault() != null;
        }
        #endregion

        #region Save Vote
        public static bool SaveVote(Vote vote)
        {
            var votes = GetVotes();
            if (votes == null)
            {
                ErrorLogUtility.LogError("GetTopics() returned a null value.", "Vote.SaveTopic()");
                return false;
            }
            else
            {
                if (CheckSpecificAddressVoteOnTopic(vote.Address, vote.TopicUID, vote.BlockHeight))
                {
                    return false;
                }
                else
                {
                    votes.InsertSafe(vote);
                    return true;
                }
            }

        }
        #endregion

        #region Build
        public bool Build(VoteCreate vote)
        {
            try
            {
                TopicUID = vote.TopicUID;
                VoteType = vote.VoteType;
                Address = Globals.ValidatorAddress;
                return true;
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Unknown Error: {ex.ToString()}", "Vote.Build()");
            }            

            return false;
        }
        #endregion

        #region Create Vote Transaction
        public static async Task<(Transaction?, string)> CreateVoteTx(Vote vote)
        {
            Transaction? voteTx = null;
            var address = vote.Address;

            var account = AccountData.GetSingleAccount(address);
            if (account == null)
            {
                ErrorLogUtility.LogError($"Address is not found for : {address}", "Vote.CreateVoteTx()");
                return (null, $"Address is not found for : {address}");
            }

            var txData = "";
            var timestamp = TimeUtil.GetTime();

            BigInteger b1 = BigInteger.Parse(account.GetKey, NumberStyles.AllowHexSpecifier);//converts hex private key into big int.
            PrivateKey privateKey = new PrivateKey("secp256k1", b1);

            txData = JsonConvert.SerializeObject(new { Function = "TopicVote()", Vote = vote });

            voteTx = new Transaction
            {
                Timestamp = timestamp,
                FromAddress = address,
                ToAddress = "Vote_Base",
                Amount = 0.0M,
                Fee = 0,
                Nonce = AccountStateTrei.GetNextNonce(address),
                TransactionType = TransactionType.VOTE,
                Data = txData
            };

            voteTx.Fee = FeeCalcService.CalculateTXFee(voteTx);

            voteTx.Build();

            var txHash = voteTx.Hash;
            var sig = SignatureService.CreateSignature(txHash, privateKey, account.PublicKey);
            if (sig == "ERROR")
            {
                ErrorLogUtility.LogError($"Signing TX failed for Topic Request on address {address}.", "Vote.CreateVoteTx()");
                return (null, $"Signing TX failed for Topic Request on address {address}.");
            }

            voteTx.Signature = sig;

            try
            {
                if (voteTx.TransactionRating == null)
                {
                    var rating = await TransactionRatingService.GetTransactionRating(voteTx);
                    voteTx.TransactionRating = rating;
                }

                var result = await TransactionValidatorService.VerifyTX(voteTx);//MODIFY THIS FOR VOTE RULES!
                if (result.Item1 == true)
                {
                    voteTx.TransactionStatus = TransactionStatus.Pending;
                    using var send = NodeShutdown.BeginSend();
                    await TransactionData.AddToPool(voteTx);
                    await TransactionData.AddTxToWallet(voteTx, true);
                    await AccountData.UpdateLocalBalance(voteTx.FromAddress, (voteTx.Fee + voteTx.Amount));
                    await P2PValidatorClient.SendTXMempool(voteTx);//send out to mempool
                    return (voteTx, "Success");
                }
                else
                {
                    ErrorLogUtility.LogError($"Transaction Failed Verify and was not Sent to Mempool. Error: {result.Item2}", "Vote.CreateVoteTx()");
                    return (null, $"Transaction Failed Verify and was not Sent to Mempool. Error: {result.Item2}");
                }
            }
            catch (Exception ex)
            {                
                Console.WriteLine("Error: {0}", ex.ToString());
            }

            return (null, "Error. Please see message above.");
        }

        #endregion
    }

    #region Enums
    public enum VoteType
    {
        No,
        Yes
    }

    #endregion
}
