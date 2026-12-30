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
            PausableLoop.RunAsync(StepAsync, 5_000, "FinalityVoteService.VoteLoop");

        /// <summary>One turn of the loop.</summary>
        internal static async Task StepAsync()
        {
            try { await VoteOnceAsync(); }
            catch (Exception ex) { ErrorLogUtility.LogError($"[Finality] vote: {ex.Message}", "FinalityVoteService.VoteLoop"); }
            try { await GatherOnceAsync(); }
            catch (Exception ex) { ErrorLogUtility.LogError($"[Finality] gather: {ex.Message}", "FinalityVoteService.VoteLoop"); }
            try { SeatRollCallService.Listen(); await SeatRollCallService.RelayOnceAsync(); }
            catch (Exception ex) { ErrorLogUtility.LogError($"[Finality] roll call: {ex.Message}", "FinalityVoteService.VoteLoop"); }
        }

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
            var targetEpoch = TargetEpochAt(tip);
            if (targetEpoch <= Finality.FirstEpoch) return "no checkpoint to vote for yet";
            // A vote already signed for this target is sent again, the same text, until a block carries it: a send that
            // failed, or a restart between saving and sending, must not lose it. Never a different vote.
            if (FinalityVoteRecord.BindingSignedFor(targetEpoch) is { } saved)
                return await ResendAsync(saved, tip, self, key, publicKey);
            var source = Finality.LastJustified();
            if (source == null || source.Epoch >= targetEpoch) return "no justified source below the target";
            var targetHeight = FinalityVote.HeightOf(targetEpoch);
            // The same test counting applies: a voter of the link, its bond held at the target.
            if (!Finality.Countable(self, Finality.VotersFor(source.Epoch, targetEpoch), targetHeight, null)) return "not a voter of this link";
            if (targetHeight >= Globals.SignedReserveWaitHeight && LongDatedAsItCame(targetHeight)) return "the checkpoint was dated long before it came";
            var targetHash = BlockchainData.StoredBlockHashAt(targetHeight);
            var commitment = CheckpointCommitment.At(targetHeight)?.Commitment;
            if (targetHash == null || string.IsNullOrEmpty(commitment)) return "the checkpoint or its commitment is not held";
            var vote = new FinalityVote
            {
                ChainId = ConsensusMessageFormatter.ChainIdAt(targetHeight), SourceEpoch = source.Epoch, SourceHash = source.Hash.ToLowerInvariant(),
                TargetEpoch = targetEpoch, TargetHash = targetHash.ToLowerInvariant(), TargetCommitment = commitment, Voter = self,
            };
            var (signature, refusal) = FinalityVoteRecord.TrySign(vote, key, publicKey);
            if (signature == null) return $"not signed: {refusal}";
            await SendAsync(vote, signature, tip, self);
            return vote.Text;
        }

        /// <summary>
        /// Whether the block at <paramref name="height"/> was dated more than <see cref="TermEnd.UnsignedSeconds"/> before this node took it, or before now when it did not note that.
        /// Its maker chose the date, and what waits by the chain's dates waits as long only if the validators signed them near their own time (Finality.SignedDateBefore). A chain that
        /// stood still after the block makes no difference to a node that noted it; one that did not signs the next checkpoint.
        /// </summary>
        private static bool LongDatedAsItCame(long height) =>
            (VreeElection.DatedBackBy(height, height) ?? TimeUtil.GetTime() - BlockchainData.StoredBlockTimeAt(height)) > TermEnd.UnsignedSeconds;

        /// <summary>Seconds between sends of a vote no block has carried yet.</summary>
        public const int ResendSeconds = 60;
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<long, long> LastSent = new();

        private static async Task<string> ResendAsync(FinalityVoteRecord.SignedVote saved, long tip, string self, VerifiedXCore.EllipticCurve.PrivateKey key, string publicKey)
        {
            if (!FinalityVote.TryParse(saved.Text, out var vote, out _)) return "voted already";
            if (Finality.VoteCarried(vote!.TargetEpoch, self)) return "voted already, and carried";
            var now = TimeUtil.GetTime();
            if (LastSent.TryGetValue(vote.TargetEpoch, out var at) && now - at < ResendSeconds) return "voted already, sent recently";
            // The same text signed again (the record allows it, after a flush): the vote is unchanged.
            var (signature, refusal) = FinalityVoteRecord.TrySign(vote, key, publicKey);
            if (signature == null) return $"not resent: {refusal}";
            await SendAsync(vote, signature, tip, self);
            return "resent: " + vote.Text;
        }

        private static async Task SendAsync(FinalityVote vote, string signature, long tip, string self)
        {
            LastSent[vote.TargetEpoch] = TimeUtil.GetTime();
            foreach (var old in LastSent.Keys.Where(e => e < vote.TargetEpoch - Globals.FinalityVoteKeepEpochs).ToList()) LastSent.TryRemove(old, out _);
            FinalityVotePool.Receive(vote.Text, signature);
            var json = Newtonsoft.Json.JsonConvert.SerializeObject(new FinalityVoteMessage { Text = vote.Text, Signature = signature });
            var set = ValidatorSeats.SetInForceAt(tip + 1);
            var seats = (set?.Members ?? new List<string>()).Where(a => a != self).Select(a => (Address: a, Row: ValidatorSeats.Row(a))).ToList();
            // A seat not in this node's directory, or there under another address, is sent the vote at its last address on chain
            // too: a vote heard is what keeps this seat in P when a committee leaves its messages out (SeatRollCall).
            var ips = seats
                .SelectMany(s => new[] { Globals.NetworkValidators.TryGetValue(s.Address, out var nv) ? nv?.IPAddress : null, s.Row == null ? null : VerifiedXCore.Bitcoin.Services.BaseSignerSetPolicy.LastAddressOf(s.Row) })
                .Where(ip => !string.IsNullOrEmpty(ip)).Select(ip => ip!.Replace("::ffff:", "")).Distinct().ToList();
            if (set?.MemberAddresses != null) LookUpAddresses(seats.Select(s => s.Row).OfType<ValidatorSeatRow>());
            await Task.WhenAll(ips.Select(ip => Post(ip, json)));
        }

        /// <summary>The look-up of addresses that are on no row, while it runs.</summary>
        internal static Task AddressLookUp { get; private set; } = Task.CompletedTask;

        /// <summary>
        /// Looks up the last address of seats that had asked to leave before the roll call's first change point: their rows keep none.
        /// Aside, one at a time: it may read far back, and voting does not wait for it. The next vote goes to what it found.
        /// </summary>
        private static void LookUpAddresses(IEnumerable<ValidatorSeatRow> rows)
        {
            if (!AddressLookUp.IsCompleted) return;
            var missing = VerifiedXCore.Bitcoin.Services.BaseSignerSetPolicy.ToFind(rows);
            if (missing.Count == 0) return;
            AddressLookUp = Task.Run(() =>
            {
                try { DbBackgroundWork.Run(() => VerifiedXCore.Bitcoin.Services.BaseSignerSetPolicy.FindAddresses(missing)); }
                catch (Exception ex) { ErrorLogUtility.LogError($"[Finality] addresses not looked up: {ex.Message}", "FinalityVoteService.LookUpAddresses"); }
            });
        }

        internal static void ResetForTests() => LastSent.Clear();

        /// <summary>Blocks between one caster's turn to gather a checkpoint's votes and the next caster's.</summary>
        public const int GatherTurnBlocks = 2;

        /// <summary>
        /// Pure: whether this caster gathers votes for <paramref name="targetEpoch"/> into a transaction at
        /// <paramref name="height"/>. Every caster gathered every vote as soon as a block could carry it, so the casters
        /// each sent a transaction for the same votes and all but the first were refused on every hop. Now the casters,
        /// in address order, take turns from the one the epoch names: it gathers as soon as the votes are includable,
        /// each next one <see cref="GatherTurnBlocks"/> later if they are still not carried or waiting in its mempool.
        /// A caster down or behind delays the votes and never loses them. With no caster list, every caster gathers at once.
        /// </summary>
        public static bool GathersNow(long targetEpoch, long height, string? self, IEnumerable<string?> casters)
        {
            var ring = casters.Where(a => !string.IsNullOrEmpty(a)).Select(a => a!).Distinct(StringComparer.Ordinal)
                .OrderBy(a => a, StringComparer.Ordinal).ToList();
            if (ring.Count == 0) return true;
            var first = (int)(targetEpoch % ring.Count);
            var at = string.IsNullOrEmpty(self) ? -1 : ring.IndexOf(self);
            var turn = at < 0 ? ring.Count : (at - first + ring.Count) % ring.Count;   // a caster not in the list goes last
            var includableFrom = FinalityVote.HeightOf(targetEpoch) + Globals.FinalityVoteDelayBlocks;
            return height >= includableFrom + (long)turn * GatherTurnBlocks;
        }

        /// <summary>On a caster: puts the votes a block can carry now into transactions. Returns how many were submitted.</summary>
        public static async Task<int> GatherOnceAsync()
        {
            var tip = Globals.LastBlock?.Height ?? 0;
            if (!Globals.IsBlockCaster || !Finality.Active(tip + 1)) return 0;
            var submitted = 0;
            // Votes already waiting in the mempool are left out first, so new ones are not held back behind them.
            var pending = BtcAttestTxValidator.FinalityVoteKeysInMempool();
            var self = Globals.ValidatorAddress;
            var casters = Globals.BlockCasters.Select(c => c.ValidatorAddress).ToList();
            var fresh = Finality.Includable(tip + 1).Where(r => !pending.Contains($"{r.Vote.TargetEpoch}|{r.Vote.Voter}")
                && GathersNow(r.Vote.TargetEpoch, tip + 1, self, casters));
            foreach (var chunk in Finality.Chunks(fresh))
            {
                var (ok, _) = await Submit(BtcAttestTxValidator.Create(Models.TransactionType.FINALITY_VOTES, Finality.ToData(chunk)));
                if (ok) submitted++;
            }
            return submitted;
        }
    }
}
