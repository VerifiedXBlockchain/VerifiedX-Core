using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Services
{
    /// <summary>
    /// How electors that stand on different blocks come together. A committee can certify two blocks at one height and give each to some of
    /// the validators. An election is for the block its electors stand on, so then no two thirds sign the same one, and what the
    /// casters say is no way out: they split the validators. So while an election is open the electors take turns by the clock, and in each
    /// turn the others go over to the block of the one whose turn it is. In the turn of an honest one all honest electors stand on one
    /// block, and they elect in the rest of it. That holds only if all of them go, also from a higher block to a lower one: one elector the
    /// committee gave a block more can be the one that is missing. Everything taken is judged in full, as any other block, and what is
    /// final is never taken back.
    /// </summary>
    internal static class ElectorTurns
    {
        /// <summary>
        /// How long a turn lasts. An elector begins to go over in its first <see cref="BeginSeconds"/> only and is done within three minutes
        /// (TermEndService.BranchSeconds and HeldSeconds), so whoever has a turn keeps nobody busy in the next. Going over to one block takes
        /// seconds; what is left of the turn is for the survey of the new tip and the signatures.
        /// </summary>
        internal const long TurnSeconds = 240;
        internal const long BeginSeconds = 60;

        /// <summary>The clock the turns go by: the same on every node. Test seam.</summary>
        internal static Func<long> Now = () => TimeUtil.GetTime();
        /// <summary>The turn this node was last taken back in: once a turn.</summary>
        private static long _takenBackIn = -1;
        /// <summary>The turn in which it could not go over: the branch lies too far away, or was not given or valid.</summary>
        private static long _failedIn = -1;

        internal static void ResetForTests()
        {
            _takenBackIn = _failedIn = -1;
            Now = () => TimeUtil.GetTime();
        }

        /// <summary>How long what the electors answered counts for <see cref="Decide"/>: longer than a survey takes, and than the next one of a tip this node just went over to.</summary>
        private const long AnsweredSeconds = 120;
        /// <summary>The blocks of its own a node keeps for the way back, and their size. One that would have to take back more stays where it is.</summary>
        internal const int KeptBlocks = 300;
        internal const long KeptBytes = 64L * 1_048_576;

        /// <summary>
        /// Whether an election is open here in which this node takes turns: then nothing else takes back a block of its chain, neither a
        /// correction a caster sends nor what most peers or casters say they have. Not before enough electors to elect answered this node, and
        /// not in the rest of a turn in which it could not go over: a node on a dead branch may be too far away for that. Never by how far
        /// ahead others say they are, or a committee that gave some of them more blocks could keep moving the rest.
        /// </summary>
        internal static bool Decide()
        {
            var self = Globals.ValidatorAddress;
            if (string.IsNullOrEmpty(self) || !Globals.IsChainSynced || Globals.IsResyncing || Globals.StopAllTimers) return false;
            if (VreeService.CurrentView() is not { } view || !Open(view) || !view.Epoch.Electors.ContainsKey(self) || VreeService.LastTips(AnsweredSeconds) is not { } tips) return false;
            var now = Now();
            return !(_failedIn == now / TurnSeconds && now % TurnSeconds >= BeginSeconds)
                && view.Epoch.Electors.Count(e => e.Key != self && TipOf(e.Value, tips) != null) >= VreeElection.MinElectors - 1;
        }

        private static bool Open(VreeElection.ElectionView view) =>
            view.TipAgeSeconds >= VreeElection.ElectSeconds && !view.Epoch.Dark && VreeElection.Active(view.TipHeight + 1);

        internal static (string Ip, long Height, string Hash)? TipOf(Bitcoin.Models.VBTCValidator elector, IReadOnlyDictionary<string, (long Height, string Hash)> tips) =>
            VreeService.ContactIp(elector) is { } ip && tips.TryGetValue(ip, out var tip) ? (ip, tip.Height, tip.Hash) : null;

        /// <summary>
        /// The electors in the order in which one has the turn: the first that answers. Drawn from the seed of the election, or whoever
        /// picks an address or the moment of the stall would know long before which turns are its own.
        /// </summary>
        internal static List<string> OrderIn(long turn, string seed, IEnumerable<string> electors) => VreeElection.Ranked($"VFX_ELECTOR_TURN|{seed}|{turn}", electors);

        /// <summary>
        /// The height up to which this node keeps its blocks: the last final one. Where votes make nothing final yet, as deep as a chain
        /// changes by itself: what is done on Bitcoin for a block waits for no more than that (FrostSigningAuthorization.WithdrawalSigningDepth). Null when it cannot be read.
        /// </summary>
        private static long? KeptThrough(long tip) =>
            Finality.FinalThrough() is not long final ? null
            : final >= 0 && tip + 1 >= Globals.FinalityEnforceHeight ? final : Math.Max(0, tip - ForkChoiceUtility.MAX_REORG_DEPTH);

        /// <summary>Whether an election for this very tip was ratified and is about to begin. The record of a rotation takes effect on whichever block comes before it.</summary>
        private static bool Ratified(VreeElection.ElectionView view) =>
            VreeElection.SawRatified(view.TipHash, view.TipHeight + 1);

        /// <summary>
        /// Goes over to the block of the elector whose turn it is, higher or lower, when it is not on this node's chain. Not away from a tip
        /// whose election was ratified and has not begun, unless that elector has a certified block above this node's. When the branch
        /// cannot be taken this node goes back to its own blocks, unless it took a block with an election on the way (<see cref="PutBackAsync"/>).
        /// True when the chain was changed.
        /// </summary>
        internal static async Task<bool> TakeTurnAsync(VreeElection.ElectionView view, string self)
        {
            var now = Now();
            var turn = now / TurnSeconds;
            // One that began late in the last turn may wait for blocks nobody gives: it must not hold this node up in this turn too.
            if (now % TurnSeconds < BeginSeconds && Open(view) && ForkRecoveryUtility.IsRecoveryInProgress) BlockDownloadService.RequestAbort();
            if (now % TurnSeconds >= BeginSeconds || turn == _takenBackIn || !Open(view) || VreeService.SurveyedTips(view) is not { } tips || KeptThrough(view.TipHeight) is not long kept) return false;
            _failedIn = -1; // tried again at every look in the first minute
            foreach (var address in OrderIn(turn, view.Epoch.Seed, view.Epoch.Electors.Keys))
            {
                if (address == self) return false;
                if (TipOf(view.Epoch.Electors[address], tips) is not { } tip || tip.Height <= kept) continue; // no answer, or it still catches up
                if (tip.Height <= view.TipHeight && Ratified(view)) return false;
                // One block above this node's at most: that it is ahead is only a word until it gives that block. The rest comes as to any node that is behind.
                var height = Math.Min(tip.Height, view.TipHeight + 1);
                var hash = tip.Height == height ? tip.Hash : await ForkDetectionService.GetPeerHashAtHeightAsync(tip.Ip, height);
                return string.IsNullOrEmpty(hash) ? Failed(turn) : await GoOverAsync(view.TipHash, height, hash, tip.Ip, kept, turn);
            }
            return false;
        }

        private static bool Failed(long turn)
        {
            _failedIn = turn;
            return false;
        }

        /// <summary>As <see cref="Failed(long)"/>, but not when the chain went on here meanwhile: that says nothing about how far away the branch is.</summary>
        private static bool Failed(long turn, string tipHash) => Globals.LastBlock.Hash == tipHash && Failed(turn);

        private static async Task<bool> GoOverAsync(string tipHash, long height, string hash, string ip, long kept, long turn)
        {
            using var unit = DbBackgroundWork.Enter(); // closing the stores waits for it
            if (!unit.Entered || ForkRecoveryUtility.IsRecoveryInProgress || RecoverySourcePolicy.IsActive) return false;
            if (await TermEndService.BranchDownAsync(height, hash, kept, ip) is not { } branch) return Failed(turn, tipHash);
            if (branch.Count == 0 || branch.Peek().Height > Globals.LastBlock.Height) return false; // on this node's own chain
            if (OwnFrom(branch.Peek().Height) is not { } own) return Failed(turn);

            // Not when the chain went on here while the elector was asked.
            var times = StateData.TimesTakenBack;
            var taken = await TermEndService.TakeBranchAsync(branch, ip, "ElectorTurns", _ => _takenBackIn == turn || Globals.LastBlock.Hash == tipHash, _ => _takenBackIn = turn);
            CasterLogUtility.Log($"VREE: {(taken ? "went over" : "did not get over")} from block {height} of this node to {hash[..Math.Min(16, hash.Length)]} of the elector at {ip}, whose turn it is.", "VREE");
            if (StateData.TimesTakenBack == times) return taken || Failed(turn, tipHash);
            if (taken) return true;
            try { await PutBackAsync(own); }
            finally { Failed(turn); } // not before its own blocks are back: from then on others may take back blocks here
            return true;
        }

        /// <summary>This node's blocks from a height on, kept for the way back, as nobody may have them once every elector went over. Null when they are too many.</summary>
        private static List<Block>? OwnFrom(long from)
        {
            var (own, bytes) = (new List<Block>(), 0L);
            for (var height = from; height <= Globals.LastBlock.Height; height++)
            {
                if (own.Count >= KeptBlocks || BlockchainData.GetBlockByHeight(height) is not { } block || (bytes += BlockStaging.LocalSize(block)) > KeptBytes) return null;
                own.Add(block);
            }
            return own;
        }

        /// <summary>
        /// Takes this node's own blocks again, the lowest first. Not over a block with a ratified election that was valid on the elector's
        /// branch, when the lowest of this node's own blocks carries none that matches or outranks it: nodes on that block never leave it for
        /// this branch (VreeElection.CrossingRefusal), so this one stays there, and the elected committee's blocks follow.
        /// </summary>
        private static async Task PutBackAsync(List<Block> own)
        {
            foreach (var block in own)
            {
                bool Back() => Globals.LastBlock.Height >= block.Height && BlockchainData.GetBlockHashByHeight(block.Height) == block.Hash;
                // Twice, as another block may take its place while it is judged: that one makes room then.
                for (var tries = 0; tries < 2 && !Back(); tries++)
                {
                    if (Globals.LastBlock.Height >= block.Height)
                    {
                        await ForkRecoveryUtility.DeepReorgAsync(block.Height, block.Hash, "", "ElectorTurns", block, download: false);
                        continue;
                    }
                    ForkRecoveryUtility.ApproveIfCertified(block);
                    await BlockValidatorService.ValidateBlock(block, false);
                }
                if (!Back()) return;
            }
        }
    }
}
