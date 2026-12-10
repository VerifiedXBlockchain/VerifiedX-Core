using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Services
{
    /// <summary>
    /// The network side of finality (Globals.FinalityVoteHeight): a seat votes for each checkpoint once
    /// Globals.FinalityVoteDelayBlocks blocks are on it, from the newest checkpoint justified in its state, keeps the vote
    /// and posts it to every seat; casters gather the votes a block can carry into FINALITY_VOTES transactions. Node-local:
    /// what a vote means to a block is Finality's.
    /// </summary>
    public static class FinalityVoteService
    {
        /// <summary>This node's validator key. Test seam.</summary>
        internal static Func<(string Address, VerifiedXCore.EllipticCurve.PrivateKey? Key, string PublicKey)> LocalKey = () => VreeService.LocalKey();

        /// <summary>Posts a vote to a seat's validator API. Test seam.</summary>
        internal static Func<string, string, Task<string?>> Post = (ip, json) => VreeService.HttpPost(ip, "FinalityVote", json);

        /// <summary>Submits a votes transaction to this node's mempool and its peers. Test seam.</summary>
        internal static Func<Models.Transaction, Task<(bool Ok, string Why)>> Submit = tx => BtcReportService.SubmitAsync(tx);

        public static Task VoteLoop() =>
            PausableLoop.RunAsync(async () =>
            {
                try { await VoteOnceAsync(); }
                catch (Exception ex) { ErrorLogUtility.LogError($"[Finality] vote: {ex.Message}", "FinalityVoteService.VoteLoop"); }
                try { await GatherOnceAsync(); }
                catch (Exception ex) { ErrorLogUtility.LogError($"[Finality] gather: {ex.Message}", "FinalityVoteService.VoteLoop"); }
            }, 5_000, "FinalityVoteService.VoteLoop");

        /// <summary>The checkpoint this node would vote for at <paramref name="tip"/>: the newest with the delay on it.</summary>
        public static long TargetEpochAt(long tip) => FinalityVote.EpochOf(Math.Max(0, tip - Globals.FinalityVoteDelayBlocks));

        /// <summary>
        /// Builds, signs and posts this node's vote for the newest checkpoint with the delay on it, if this node is a seat and
        /// has not voted for it. Returns the vote's text, or why none was made.
        /// </summary>
        public static async Task<string> VoteOnceAsync()
        {
            var tip = Globals.LastBlock?.Height ?? 0;
            if (!Globals.IsChainSynced || !Finality.Active(tip)) return "not synced, or finality is not active";
            var (self, key, publicKey) = LocalKey();
            if (string.IsNullOrEmpty(self) || key == null) return "no validator key";
            if (!ValidatorSeats.IsSeatAt(self, tip + 1)) return "not a seat";
            var targetEpoch = TargetEpochAt(tip);
            if (targetEpoch <= Finality.FirstEpoch) return "no checkpoint to vote for yet";
            if (FinalityVoteRecord.Signed().Any(s => s.Id == targetEpoch)) return "voted already";
            var source = Finality.LastJustified();
            if (source == null || source.Epoch >= targetEpoch) return "no justified source below the target";
            var targetHeight = FinalityVote.HeightOf(targetEpoch);
            var target = BlockchainData.GetBlockByHeight(targetHeight);
            var commitment = CheckpointCommitment.At(targetHeight)?.Commitment;
            if (target == null || string.IsNullOrEmpty(commitment)) return "the checkpoint or its commitment is not held";
            var vote = new FinalityVote
            {
                ChainId = ConsensusMessageFormatter.ChainIdAt(targetHeight), SourceEpoch = source.Epoch, SourceHash = source.Hash.ToLowerInvariant(),
                TargetEpoch = targetEpoch, TargetHash = target.Hash.ToLowerInvariant(), TargetCommitment = commitment, Voter = self,
            };
            var (signature, refusal) = FinalityVoteRecord.TrySign(vote, key, publicKey);
            if (signature == null) return $"not signed: {refusal}";
            FinalityVotePool.Receive(vote.Text, signature);
            var json = Newtonsoft.Json.JsonConvert.SerializeObject(new FinalityVoteMessage { Text = vote.Text, Signature = signature });
            var seats = ValidatorSeats.SetInForceAt(tip + 1)?.Members ?? new List<string>();
            var ips = seats.Where(a => a != self)
                .Select(a => Globals.NetworkValidators.TryGetValue(a, out var nv) ? nv?.IPAddress : null)
                .Where(ip => !string.IsNullOrEmpty(ip)).Select(ip => ip!.Replace("::ffff:", "")).Distinct().ToList();
            await Task.WhenAll(ips.Select(ip => Post(ip, json)));
            return vote.Text;
        }

        /// <summary>On a caster: puts the votes a block can carry now into transactions. Returns how many were submitted.</summary>
        public static async Task<int> GatherOnceAsync()
        {
            var tip = Globals.LastBlock?.Height ?? 0;
            if (!Globals.IsBlockCaster || !Finality.Active(tip + 1)) return 0;
            var submitted = 0;
            foreach (var chunk in Finality.Includable(tip + 1))
            {
                var votes = Finality.Parse(Finality.ToData(chunk), tip + 1);
                if (votes == null || BtcAttestTxValidator.FinalityVotesInMempool(votes)) continue;
                var (ok, _) = await Submit(BtcAttestTxValidator.Create(Models.TransactionType.FINALITY_VOTES, Finality.ToData(chunk)));
                if (ok) submitted++;
            }
            return submitted;
        }
    }
}
