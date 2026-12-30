using Newtonsoft.Json;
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
    /// final is never taken back. A branch longer than a turn is taken in several: a node stays as far up as it came, on a block that any
    /// elector could have named as its own, and goes on from there.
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
        /// <summary>The height this node was on its way to when a turn ended before the branch did: the next one goes on up to there.</summary>
        private static long _onTheWayTo = -1;
        /// <summary>When this node was last done going over (long.MaxValue while it does).</summary>
        private static long _wentOverAt;

        internal static void ResetForTests()
        {
            _wentOverAt = 0;
            _takenBackIn = _failedIn = _onTheWayTo = -1;
            Now = () => TimeUtil.GetTime();
        }

        /// <summary>
        /// How long what the electors answered counts for <see cref="Decide"/>: longer than a survey takes, and than the next one of a tip this node just went over to. No survey
        /// is made while it goes over, so it is counted from the end of that too, however long it took.
        /// </summary>
        private const long AnsweredSeconds = 120;
        /// <summary>
        /// How many blocks of a branch an elector names one after the other, from the top, before this node goes over: so few that there is time for them
        /// (TermEndService.BranchSeconds) however slowly each is given. Where a branch begins that parts further down is searched for (<see cref="BranchAsync"/>).
        /// </summary>
        internal const int NamedBlocks = 15;
        /// <summary>This node's own blocks while it goes over (<see cref="KeepOwn"/>). As many as the branches are long, so not in memory.</summary>
        internal static string OwnBlocksFile => Path.Combine(GetPathUtility.GetDatabasePath(), "ElectorTurnsOwnBlocks.txt");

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
            if (VreeService.CurrentView() is not { } view || !Open(view) || !view.Epoch.Electors.ContainsKey(self) 
                || VreeService.LastTips(TimeUtil.GetTime() - _wentOverAt < AnsweredSeconds ? long.MaxValue : AnsweredSeconds) is not { } tips) return false;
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
        /// When only the time was up it stays where it came to, and goes on in a later turn, but not after it left a tip with such an election.
        /// True when the chain was changed.
        /// </summary>
        internal static async Task<bool> TakeTurnAsync(VreeElection.ElectionView view, string self)
        {
            var now = Now();
            var turn = now / TurnSeconds;
            if (view.TipHeight >= _onTheWayTo) _onTheWayTo = -1; // it got there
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
                // But on the way up a long branch as high as this node was before: its peers may all have the branch it left.
                var height = Math.Min(tip.Height, Math.Max(view.TipHeight + 1, _onTheWayTo));
                var hash = tip.Height == height ? tip.Hash : await ForkDetectionService.GetPeerHashAtHeightAsync(tip.Ip, height);
                return string.IsNullOrEmpty(hash) ? Failed(turn) : await GoOverAsync(view, height, hash, tip.Ip, kept, turn);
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

        private static async Task<bool> GoOverAsync(VreeElection.ElectionView view, long height, string hash, string ip, long kept, long turn)
        {
            var (tipHash, tipHeight, ratified) = (view.TipHash, view.TipHeight, Ratified(view));
            using var unit = DbBackgroundWork.Enter(); // closing the stores waits for it
            if (!unit.Entered || ForkRecoveryUtility.IsRecoveryInProgress || RecoverySourcePolicy.IsActive) return false;
            if (await BranchAsync(height, hash, kept, ip) is not { } branch) return Failed(turn, tipHash);
            // On this node's own chain, unless it is on its way up there: then the last block too.
            if (branch.Count == 0 || (branch[0].Height > Globals.LastBlock.Height && height > _onTheWayTo)) return false;
            _wentOverAt = long.MaxValue;
            try
            {
                if (!KeepOwn(branch[0].Height)) return Failed(turn);

                // Not when the chain went on here while the elector was asked.
                var times = StateData.TimesTakenBack;
                var taken = await TermEndService.TakeBranchAsync(branch, ip, "ElectorTurns", _ => _takenBackIn == turn || Globals.LastBlock.Hash == tipHash, _ => _takenBackIn = turn);
                CasterLogUtility.Log($"VREE: {taken switch { TermEndService.BranchTaken.All => "went over", TermEndService.BranchTaken.PartWay => $"came as far as block {Globals.LastBlock.Height} on the way", _ => "did not get over" }} from block {tipHeight} of this node to {height} {hash[..Math.Min(16, hash.Length)]} of the elector at {ip}, whose turn it is.", "VREE");
                if (StateData.TimesTakenBack == times) return taken == TermEndService.BranchTaken.All || Failed(turn, tipHash);
                if (taken == TermEndService.BranchTaken.All) return true;
                if (taken == TermEndService.BranchTaken.PartWay && !ratified && !Ratified(view)) // nor when it was ratified meanwhile
                {
                    _onTheWayTo = Math.Max(height, _onTheWayTo);
                    return true;
                }
                try { await PutBackAsync(File.ReadLines(OwnBlocksFile).Select(TermEndService.BlockFrom).OfType<Block>()); }
                finally { Failed(turn); } // not before its own blocks are back: from then on others may take back blocks here
                return true;
            }
            finally
            {
                _wentOverAt = TimeUtil.GetTime();
                try { File.Delete(OwnBlocksFile); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // written anew the next time
            }
        }

        /// <summary>
        /// The heights of an elector's branch from the one after the last common block up to <paramref name="height"/>, the lowest first, each with its hash when it is short. Of a long
        /// one only the last has its hash, and the place where it parts from this node's chain is known by a few hashes in between (GetBlockHash): a wrong answer leads to a block that does
        /// not follow on this node's, and nothing is taken back for that. Null when the elector does not say in time, or does not give the block it named, or they part at <paramref name="kept"/> or below it.
        /// </summary>
        private static async Task<List<(long Height, string? Hash)>?> BranchAsync(long height, string hash, long kept, string ip)
        {
            async Task<bool?> SameAt(long at) =>
                await ForkDetectionService.GetPeerHashAtHeightAsync(ip, at) is { Length: > 0 } its ? its == BlockchainData.GetBlockHashByHeight(at) : null;

            var began = TermEnd.Seconds();
            var (same, other) = (kept, height - NamedBlocks);
            if (other <= kept || await SameAt(other) != false)
                return (await TermEndService.BranchDownAsync(height, hash, kept, ip))?.Select(b => (b.Height, (string?)b.Hash)).ToList();
            if (await TermEndService.NamedAsync(ip, height, hash) == null || await SameAt(kept) != true) return null;
            while (other - same > 1)
            {
                if (DbBackgroundWork.CloseRequested || TermEnd.Seconds() - began >= TermEndService.BranchSeconds) return null;
                var middle = same + (other - same) / 2;
                if (await SameAt(middle) is not { } common) return null;
                if (common) same = middle; else other = middle;
            }
            var branch = new List<(long Height, string? Hash)>();
            for (; other <= height; other++) branch.Add((other, other == height ? hash : null));
            return branch;
        }

        /// <summary>Writes this node's blocks from a height on to a file for the way back, one a line, as nobody may have them once every elector went over. False when it cannot.</summary>
        private static bool KeepOwn(long from)
        {
            try
            {
                using var file = File.CreateText(OwnBlocksFile);
                for (var height = from; height <= Globals.LastBlock.Height; height++)
                {
                    if (BlockchainData.GetBlockByHeight(height) is not { } block) return false;
                    file.WriteLine(JsonConvert.SerializeObject(block));
                }
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                CasterLogUtility.Log($"VREE: this node does not go over, as its own blocks could not be kept: {ex.Message}", "VREE");
                return false;
            }
        }

        /// <summary>
        /// Takes this node's own blocks again, the lowest first. Not over a block with a ratified election that was valid on the elector's
        /// branch, when the lowest of this node's own blocks carries none that matches or outranks it: nodes on that block never leave it for
        /// this branch (VreeElection.CrossingRefusal), so this one stays there, and the elected committee's blocks follow.
        /// </summary>
        private static async Task PutBackAsync(IEnumerable<Block> own)
        {
            foreach (var block in own)
            {
                if (DbBackgroundWork.CloseRequested) return; // it waits for no more than the block under way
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
