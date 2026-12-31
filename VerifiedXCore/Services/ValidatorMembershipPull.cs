using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Services
{
    /// <summary>
    /// A validator that is not a caster pulls the caster membership record chain once a minute (the caster loop's own
    /// cadence) from the casters it knows, the members of its own head record and the bootstrap seeds, and adopts what
    /// verifies (CasterDiscoveryService.FetchAndAdoptMembershipAsync: full successor validation, contested seqs refused).
    ///
    /// Until this (20 October 2026) a non-caster adopted records only in ValidatorNode.GetBlockcasters, which runs
    /// discovery only while its caster list is empty, so only at startup; every periodic pull lived in the caster
    /// round loop, and a finalized record was pushed only to the committee and to the validators connected to the
    /// minting caster at that moment. A validator restarted after a promotion kept an older record for good. On
    /// testnet its committee was then the three seeds, so it refused every block whose certificate carried fewer
    /// than two seed signatures (about one block in eight), fell behind, could not serve the block it had won, and
    /// the casters took the round: 54% of blocks to casters before the restart, 73% after it.
    ///
    /// A node that does not validate at all pulls too (<see cref="RunLoop"/>): block validation counts a bridge exit's
    /// caster votes against the record (BridgeCasterConsensus.VerifyBoundVotes), and on testnet, 10 November 2026, a
    /// wallet node without one judged them by the three seeds, refused the first pool unlock the committee voted
    /// (block 129,878) and stopped there for good.
    /// </summary>
    public static class ValidatorMembershipPull
    {
        /// <summary>Seconds between pulls; the same as the caster loop's RECORD_PULL_SECONDS.</summary>
        public const int PullSeconds = 60;

        /// <summary>
        /// Seconds after the last pull at which a requested pull (<see cref="RequestSoon"/>) runs: a node refusing blocks
        /// for want of a record asks again this soon, not a full <see cref="PullSeconds"/> later.
        /// </summary>
        public const int RetrySeconds = 10;

        private static DateTime _lastPullUtc = DateTime.MinValue;
        private static DateTime _nextDueUtc = DateTime.MinValue;
        private static readonly object DueLock = new();
        private static readonly SemaphoreSlim Gate = new(1, 1);

        /// <summary>Tests only: whether a pull is running.</summary>
        internal static bool PullRunning => Gate.CurrentCount == 0;

        internal static void ResetForTests()
        {
            lock (DueLock) { _lastPullUtc = DateTime.MinValue; _nextDueUtc = DateTime.MinValue; }
        }

        /// <summary>Seconds until the next pull may run (0 when it is due).</summary>
        internal static double SecondsUntilDue()
        {
            lock (DueLock) return Math.Max(0, (_nextDueUtc - DateTime.UtcNow).TotalSeconds);
        }

        /// <summary>
        /// Brings the next pull forward to <see cref="RetrySeconds"/> after the last one, never later than it was. Block
        /// validation calls this when it refuses the next block because this node has no record while its peers do, or
        /// on the caster committee in the record it holds (a certificate, a bridge transaction's votes or sender): its
        /// peers may hold a newer record and have judged the block by another committee.
        /// </summary>
        public static void RequestSoon()
        {
            lock (DueLock)
            {
                var soon = _lastPullUtc == DateTime.MinValue ? DateTime.MinValue : _lastPullUtc.AddSeconds(RetrySeconds);
                if (soon < _nextDueUtc) _nextDueUtc = soon;
            }
        }

        /// <summary>The longest block validation waits for the pull a refused block asked for (a peer's answer is given 4 s).</summary>
        public const int WaitSeconds = 6;

        /// <summary>As <see cref="WaitSeconds"/>; a test shortens it.</summary>
        internal static TimeSpan Wait = TimeSpan.FromSeconds(WaitSeconds);

        /// <summary>
        /// For block validation, after it refused a block on the committee in this node's record and called
        /// <see cref="RequestSoon"/>: runs the pull if it is due, or waits for the one that is running, until
        /// <see cref="WaitSeconds"/> after that pull began. A pull runs no sooner than <see cref="RetrySeconds"/> after the
        /// last, so refused blocks cannot make this node ask its peers more often than that; before then, and once a pull
        /// has run longer than the wait, this returns at once.
        /// </summary>
        public static async Task PullForRefusedBlockAsync()
        {
            using var waited = new CancellationTokenSource();
            await Task.WhenAny(PullOrJoinAsync(), Task.Delay(Wait, waited.Token));
            waited.Cancel();
        }

        private static async Task PullOrJoinAsync()
        {
            try
            {
                if (await PullIfDueAsync())
                    return;
                TimeSpan left;
                lock (DueLock) left = _lastPullUtc == DateTime.MinValue ? TimeSpan.Zero : _lastPullUtc.Add(Wait) - DateTime.UtcNow;
                if (Gate.CurrentCount == 0 && left > TimeSpan.Zero && await Gate.WaitAsync(left))
                    Gate.Release();
            }
            catch { }
        }

        /// <summary>
        /// The peers asked: known casters, the head record's members, the bootstrap seeds and the peers this node is
        /// connected to, never this node. A node that does not validate knows no casters and, before its first record,
        /// no members; its connected peers are the validators it syncs from. Whatever they answer is verified back to
        /// the genesis record before it is adopted.
        /// </summary>
        public static List<string> PeerIps()
        {
            var head = CasterMembershipStore.GetCurrent();
            return Globals.BlockCasters.ToList().Select(c => c.PeerIP)
                .Concat((head?.Casters ?? new List<CasterInfo>()).Select(c => c.PeerIP))
                .Concat(SeedNodeService.GetBootstrapSeedPeers().Select(p => p.PeerIP))
                .Concat(Globals.Nodes.Values.Select(n => n.NodeIP))
                .Where(ip => !string.IsNullOrEmpty(ip))
                .Select(ip => ip!.Replace("::ffff:", ""))
                .Where(ip => ip != Globals.ReportedIP)
                .Distinct()
                .ToList();
        }

        /// <summary>
        /// Started once for every node. It is not paused while startup sync stops the timers: a node held at a block for
        /// want of the record is the one that needs it.
        /// </summary>
        public static async Task RunLoop()
        {
            while (true)
            {
                try { TakeChainRecords(); }
                catch (Exception ex) { ErrorLogUtility.LogError($"The chain's membership records could not be taken: {ex.Message}", "ValidatorMembershipPull.RunLoop()"); }
                try { await PullIfDueAsync(); }
                catch { }
                await Task.Delay(5_000);
            }
        }

        /// <summary>
        /// Gives a node (a caster too) the records of its chain where it does not hold the first or the last of them, without waiting
        /// for a block: the chain may have stopped, and with it what each block does for it (MembershipChain.AfterCommit), when the
        /// operator cleared the records, a write failed, or the blocks were taken by a build that left such a node as it was.
        /// Before the first block only another chain's records give way, to the first record the release ships: the seeds, who
        /// hold none then, sign theirs. Only where the chain begins with the first record of all (CasterMembershipStore.FollowChain).
        /// </summary>
        internal static void TakeChainRecords()
        {
            using var unit = DbBackgroundWork.Enter();
            if (!unit.Entered || !MembershipChain.Configured) return;
            var next = (Globals.LastBlock?.Height ?? -1) + 1;
            var chain = MembershipChain.ChainAt(next);
            var started = chain != null;
            if (!started && CasterMembershipStore.GetCurrent() != null && MembershipChain.ShippedAnchor() is { } first)
                chain = new List<CasterMembershipRecord> { first };
            static bool Held(CasterMembershipRecord r) =>
                string.Equals(CasterMembershipStore.GetBySeq(r.RecordSeq)?.RecordHash, r.RecordHash, StringComparison.OrdinalIgnoreCase);
            if (chain is not { Count: > 0 } || chain[0].RecordSeq != 0 || (Held(chain[0]) && Held(chain[^1]))) return;
            if (CasterMembershipStore.FollowChain(chain, next) && (Globals.IsChainSynced || !started))
                CasterMembershipService.ReconcileBlockCastersToRecord(chain[^1]);
        }

        /// <summary>
        /// Called by <see cref="RunLoop"/> and on every caster-monitor tick. Pulls when this node does not cast and the
        /// last pull is <see cref="PullSeconds"/> or more ago. Returns true when a pull ran. A changed head reconciles the
        /// caster list to the record (so the node connects to every current caster); an unchanged head leaves it alone.
        /// </summary>
        public static async Task<bool> PullIfDueAsync()
        {
            if (Globals.IsBlockCaster)
                return false;
            if (SecondsUntilDue() > 0)
                return false;
            if (!await Gate.WaitAsync(0))
                return false;
            try
            {
                lock (DueLock)
                {
                    _lastPullUtc = DateTime.UtcNow;
                    _nextDueUtc = _lastPullUtc.AddSeconds(PullSeconds);
                }
                var peers = PeerIps();
                if (peers.Count == 0)
                    return false;
                var before = CasterMembershipStore.GetCurrent()?.RecordSeq ?? -1;
                // The heads peers report tell block validation whether a record exists that this node lacks.
                await CasterDiscoveryService.FetchAndAdoptMembershipAsync(peers, reconcileWhenUnchanged: false, observeHeads: true);
                var after = CasterMembershipStore.GetCurrent()?.RecordSeq ?? -1;
                if (after != before)
                    CasterLogUtility.Log($"MEMBERSHIP: validator pull moved the record head from seq {before} to seq {after}; the caster list now follows the record.", "MEMBERSHIP");
                return true;
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Validator membership pull failed: {ex.Message}", "ValidatorMembershipPull.PullIfDueAsync()");
                return true;
            }
            finally
            {
                Gate.Release();
            }
        }
    }
}
