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
    /// block, and they elect in the rest of it. Everything taken is judged in full, as any other block.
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

        internal static void ResetForTests()
        {
            _takenBackIn = -1;
            Now = () => TimeUtil.GetTime();
        }

        /// <summary>
        /// Whether an election is open here in which this node takes turns: then nothing else takes back a block of its chain, neither a
        /// correction a caster sends nor what most peers or casters say they have. The chain that goes on is where the electors
        /// are, so a node on a dead branch gets there by the turns too. Not before enough electors to elect answered this node.
        /// </summary>
        internal static bool Decide()
        {
            var self = Globals.ValidatorAddress;
            if (string.IsNullOrEmpty(self) || !Globals.IsChainSynced || Globals.IsResyncing || Globals.StopAllTimers) return false;
            if (VreeService.CurrentView() is not { } view || !Open(view) || !view.Epoch.Electors.ContainsKey(self) || VreeService.SurveyedTips(view) is not { } tips) return false;
            return view.Epoch.Electors.Count(e => e.Key != self && TipOf(e.Value, tips) is { } tip && tip.Height >= view.TipHeight) >= VreeElection.MinElectors - 1;
        }

        private static bool Open(VreeElection.ElectionView view) =>
            view.TipAgeSeconds >= VreeElection.ElectSeconds && !view.Epoch.Dark && VreeElection.Active(view.TipHeight + 1);

        private static (string Ip, long Height, string Hash)? TipOf(Bitcoin.Models.VBTCValidator elector, IReadOnlyDictionary<string, (long Height, string Hash)> tips) =>
            VreeService.ContactIp(elector) is { } ip && tips.TryGetValue(ip, out var tip) ? (ip, tip.Height, tip.Hash) : null;

        /// <summary>The electors in the order in which one has the turn: the first that answers and is not behind.</summary>
        internal static List<string> OrderIn(long turn, IEnumerable<string> electors) => VreeElection.Ranked($"VFX_ELECTOR_TURN|{turn}", electors);

        /// <summary>
        /// Goes over to the block at this node's height of the elector whose turn it is, when that is another one. Never to a lower tip,
        /// and never away from a tip whose election was ratified and has not begun, unless the chain went on elsewhere. When the
        /// branch cannot be taken this node goes back to its own blocks. True when the chain was changed.
        /// </summary>
        internal static async Task<bool> TakeTurnAsync(VreeElection.ElectionView view, string self)
        {
            var now = Now();
            var turn = now / TurnSeconds;
            if (now % TurnSeconds >= BeginSeconds || turn == _takenBackIn || !Open(view) || VreeService.SurveyedTips(view) is not { } tips) return false;
            foreach (var address in OrderIn(turn, view.Epoch.Electors.Keys))
            {
                if (address == self) return false;
                if (TipOf(view.Epoch.Electors[address], tips) is not { } tip || tip.Height < view.TipHeight) continue;
                if (tip.Height == view.TipHeight && CasterMembershipStore.GetCurrent() is { } head && VreeElection.IsElectionRecord(head) && head.EffectiveFromHeight == view.TipHeight + 1) return false;
                var hash = tip.Height == view.TipHeight ? tip.Hash : await ForkDetectionService.GetPeerHashAtHeightAsync(tip.Ip, view.TipHeight);
                return !string.IsNullOrEmpty(hash) && !string.Equals(hash, view.TipHash, StringComparison.OrdinalIgnoreCase)
                    && await GoOverAsync(view.TipHeight, hash, tip.Ip, turn);
            }
            return false;
        }

        private static async Task<bool> GoOverAsync(long height, string hash, string ip, long turn)
        {
            using var unit = DbBackgroundWork.Enter(); // closing the stores waits for it
            if (!unit.Entered || ForkRecoveryUtility.IsRecoveryInProgress || RecoverySourcePolicy.IsActive) return false;
            if (await TermEndService.BranchDownAsync(height, hash, Finality.FinalThrough() ?? 0, ip) is not { Count: > 0 } branch) return false;

            // Kept for the way back, as nobody may have them once every elector went over.
            var from = branch.Peek().Height;
            var own = new List<Block>();
            for (var h = from; h <= Globals.LastBlock.Height && own.Count <= ForkChoiceUtility.MAX_REORG_DEPTH; h++)
                if (BlockchainData.GetBlockByHeight(h) is { } block) own.Add(block);

            var times = StateData.TimesTakenBack;
            var taken = await TermEndService.TakeBranchAsync(branch, ip, "ElectorTurns", _ => true, _ => _takenBackIn = turn);
            CasterLogUtility.Log($"VREE: {(taken ? "went over" : "did not get over")} from block {height} of this node to {hash[..Math.Min(16, hash.Length)]} of the elector at {ip}, whose turn it is.", "VREE");
            if (StateData.TimesTakenBack == times) return taken;
            if (!taken && own.Count <= ForkChoiceUtility.MAX_REORG_DEPTH) await PutBackAsync(own);
            return true;
        }

        private static async Task PutBackAsync(List<Block> own)
        {
            foreach (var block in own)
            {
                if (Globals.LastBlock.Height >= block.Height)
                {
                    if (BlockchainData.GetBlockHashByHeight(block.Height) == block.Hash) continue;
                    await ForkRecoveryUtility.DeepReorgAsync(block.Height, block.Hash, "", "ElectorTurns", block, download: false);
                }
                else
                {
                    ForkRecoveryUtility.ApproveIfCertified(block);
                    await BlockValidatorService.ValidateBlock(block, false);
                }
                if (Globals.LastBlock.Height < block.Height || BlockchainData.GetBlockHashByHeight(block.Height) != block.Hash) return;
            }
        }
    }
}
