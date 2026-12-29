using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.P2P;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Bitcoin.Services
{
    /// <summary>
    /// Handles pool-based unlocks for V3 bridge exits.
    /// When a VfxExitBurned event fires on Base, casters reach consensus and then
    /// this service builds + broadcasts a VBTC_V2_BRIDGE_POOL_UNLOCK transaction.
    /// 
    /// FIFO allocation: oldest bridge locks are consumed first. If a lock has more
    /// than needed, only a partial amount is consumed; if less, multiple locks are used.
    /// The allocation plan is deterministic and serialized into the TX so all nodes
    /// process the same state changes.
    /// </summary>
    public static class BridgePoolUnlockService
    {
        /// <summary>
        /// Compute the FIFO allocation plan for a given exit amount.
        /// Returns null if insufficient pool liquidity.
        /// </summary>
        /// <param name="exitAmountBtc">Amount of BTC to allocate.</param>
        /// <param name="excludeContractUIDs">Optional set of contract UIDs to skip during allocation
        /// (e.g. blacklisted or known-broken FROST contracts).</param>
        internal static bool Nameable(string? id) =>
            NameableText(id) && id!.Length <= MaxLockIdLength;

        /// <summary>A vault UID a plan can name: printable ASCII, not padded. Not held to the lock id's 64 (a created UID may run to 85; round 28).</summary>
        internal static bool NameableText(string? id) =>
            !string.IsNullOrWhiteSpace(id) && id == id.Trim() && id.All(c => c >= 0x20 && c <= 0x7E);

        /// <summary>A bridge lock's id at most (from the path-audit rules; older longer ones are left out of plans).</summary>
        public const int MaxLockIdLength = 64;

        /// <summary>
        /// Locks one plan names at most: a plan is one transaction under the size cap (about 150 bytes a lock). A plan over
        /// many tiny locks (made at the front of the queue on purpose, or honest dust) was refused, and every burn
        /// reaching them went unpaid (fifth review, round 27).
        /// </summary>
        public const int MaxPlanAllocations = 100;

        /// <summary>Locks below this are passed over first, and used only when no plan can be made without them.</summary>
        public const decimal PlanDustBtc = 0.0001M;

        /// <summary>
        /// The queue-order plan on every lock (the older vaults' exit and its later rounds), planned around the locks pending
        /// bridge transactions draw on (<see cref="Reserving"/>). <paramref name="forBurn"/>: the burn being planned.
        /// </summary>
        public static List<PoolUnlockAllocation>? ComputeAllocationPlan(decimal exitAmountBtc, HashSet<string>? excludeContractUIDs = null, string? forBurn = null) =>
            Reserving(forBurn, VBTCService.NextBlockHeight, pool => PlanCandidates(exitAmountBtc, excludeContractUIDs, pool, KeepsLockMinimum(VBTCService.NextBlockHeight)).FirstOrDefault(p => p != null));

        /// <summary>
        /// The same plan on the locks' committed balances alone. Only for the fail of an exit stored before exits kept their
        /// plan: it gives locks back rather than drawing on them, so locks pending draws are not to be avoided there.
        /// </summary>
        public static List<PoolUnlockAllocation>? ComputeCommittedAllocationPlan(decimal exitAmountBtc, HashSet<string>? excludeContractUIDs = null) =>
            PlanCandidates(exitAmountBtc, excludeContractUIDs, Pool()).FirstOrDefault(p => p != null);

        // ── Locks pending draws ─────────────────────────────────────────────────────────────────────────────

        /// <summary>The bridge transactions that draw on locks when they are mined.</summary>
        private static bool Draws(TransactionType type) =>
            type == TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK || type == TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC || type == TransactionType.VBTC_V2_BRIDGE_UNLOCK;

        /// <summary>
        /// The locks the bridge transactions in this node's mempool draw on, keyed as consensus matches a lock
        /// (BridgeIntraBlockGuard.AllocatedLockIds), with the amount they draw there (null when a transaction names the lock
        /// without an amount: all of it). A transaction redeeming <paramref name="forBurn"/> (by BaseBridgeService.CanonicalBurnId)
        /// is left out: a burn's own earlier unlock or exit does not stand in its way. Test seam.
        /// </summary>
        internal static Func<string?, Dictionary<string, decimal?>> PendingDraws = forBurn =>
        {
            var drawn = new Dictionary<string, decimal?>(StringComparer.Ordinal);
            var own = BaseBridgeService.CanonicalBurnId(forBurn);
            var height = VBTCService.NextBlockHeight; // read as the next block would read them
            List<Transaction> pending;
            try { pending = TransactionData.GetPool().Find(x => x.TransactionType == TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK || x.TransactionType == TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC || x.TransactionType == TransactionType.VBTC_V2_BRIDGE_UNLOCK).ToList(); }
            catch { return drawn; }
            foreach (var tx in pending)
            {
                if (!Draws(tx.TransactionType) || string.IsNullOrWhiteSpace(tx.Data)) continue;
                Newtonsoft.Json.Linq.JObject data;
                try { data = ConsensusData.ParseObject(tx.Data, height); }
                catch { continue; }
                if (own != null && (BaseBridgeService.CanonicalBurnId(data["ExitBurnTxHash"]?.ToString()) == own
                                    || BaseBridgeService.CanonicalBurnId(data["BaseBurnTxHash"]?.ToString()) == own)) continue;
                var amounts = new Dictionary<string, decimal>(StringComparer.Ordinal);
                try
                {
                    var allocations = data["Allocations"] is { } listed ? ConsensusData.ToObject<List<PoolUnlockAllocation>>(listed, height) : null;
                    foreach (var a in allocations ?? new List<PoolUnlockAllocation>())
                    {
                        var id = BridgeIntraBlockGuard.NormalizeLockId(a?.LockId);
                        if (id.Length > 0) amounts[id] = (amounts.TryGetValue(id, out var sum) ? sum : 0M) + Math.Max(0M, a!.UnlockAmount);
                    }
                }
                catch { amounts.Clear(); }
                List<string> locks;
                try { locks = BridgeIntraBlockGuard.AllocatedLockIds(data); }
                catch (Exception ex) when (StateData.IsOutOfMemory(ex)) { continue; } // as Data that does not read: at worst the plan waits its turn on one of its locks
                foreach (var id in locks)
                {
                    decimal? draw = amounts.TryGetValue(id, out var amount) ? amount : null;
                    drawn[id] = drawn.TryGetValue(id, out var before) && before is decimal b && draw is decimal d ? b + d
                        : drawn.ContainsKey(id) ? null : draw;
                }
            }
            return drawn;
        };

        private static int VaultCount(List<PoolUnlockAllocation> plan) => plan.Select(a => a.SmartContractUID).Distinct(StringComparer.Ordinal).Count();

        /// <summary>
        /// The plan <paramref name="plan"/> makes, around the locks pending bridge transactions in this node's mempool draw on.
        /// Consensus lets a block draw on a lock once, so plans that all start at the oldest lock were paid one a block while
        /// other locks could pay them. In order: the plan on the locks no pending transaction draws on; then on what each lock
        /// holds after its pending draws; then the plan on the committed balances, as before, so a burn that can be paid is
        /// never failed for want of a free lock (that last one waits its turn on a drawn lock). The first two are taken only
        /// when they draw on no more vaults than the committed plan: each vault is a Bitcoin fee on an exit and a separate
        /// position on an unlock, which costs the holder a fee a vault when it withdraws. A committed plan that draws on no
        /// pending lock is taken as it is. Which locks pay is the handling caster's choice, not a rule consensus applies.
        /// </summary>
        private static List<PoolUnlockAllocation>? Reserving(string? forBurn, long height, Func<List<VBTCBridgeLockState>, List<PoolUnlockAllocation>?> plan)
        {
            var committed = Pool();
            var asBefore = plan(committed);
            if (asBefore == null) return null;
            var drawn = PendingDraws(forBurn);
            if (drawn.Count == 0 || !asBefore.Any(a => drawn.ContainsKey(BridgeIntraBlockGuard.NormalizeLockId(a.LockId)))) return asBefore;
            var free = committed.Where(l => !drawn.ContainsKey(BridgeIntraBlockGuard.NormalizeLockId(l.LockId))).ToList();
            var leftover = committed.Select(l =>
            {
                if (!drawn.TryGetValue(BridgeIntraBlockGuard.NormalizeLockId(l.LockId), out var draw)) return l;
                if (draw is not decimal amount) return null;
                var copy = new VBTCBridgeLockState
                {
                    LockId = l.LockId, SmartContractUID = l.SmartContractUID, OwnerAddress = l.OwnerAddress, Amount = l.Amount, AmountSats = l.AmountSats,
                    UnlockedAmount = l.UnlockedAmount + amount, UnlockedAmountSats = l.UnlockedAmountSats + (long)Math.Round(amount * 100_000_000M, 0, MidpointRounding.ToZero),
                    LockTimestamp = l.LockTimestamp, LockBlockHeight = l.LockBlockHeight, IsUnlocked = l.IsUnlocked, IsBlacklisted = l.IsBlacklisted,
                };
                return copy.RemainingAmount > 0M ? copy : null;
            }).Where(l => l != null).Select(l => l!).ToList();
            foreach (var pool in new[] { free, leftover })
                if (plan(pool) is { } around && VaultCount(around) <= VaultCount(asBefore)
                    // A plan on what locks hold after pending draws is judged on the committed locks if those draws are not
                    // mined: from Globals.VaultRemainderMinimumHeight it must leave every lock it draws whole or the minimum
                    // either way.
                    && !(pool == leftover && KeepsLockMinimum(height) && LeavesLockRemainder(around, committed)))
                    return around;
            return asBefore;
        }

        /// <summary>
        /// The plans tried, in order: dust passed over; every lock in order; the largest first (more locks at the front
        /// than one plan names, each just above the dust line, say: round 28).
        /// </summary>
        private static IEnumerable<List<PoolUnlockAllocation>?> PlanCandidates(decimal exitAmountBtc, HashSet<string>? excludeContractUIDs, List<VBTCBridgeLockState>? pool = null, bool keepLockMinimum = false)
        {
            yield return Fitting(ComputeAllocationPlan(exitAmountBtc, excludeContractUIDs, passOverDust: true, largestFirst: false, pool, keepLockMinimum));
            yield return Fitting(ComputeAllocationPlan(exitAmountBtc, excludeContractUIDs, passOverDust: false, largestFirst: false, pool, keepLockMinimum));
            yield return Fitting(ComputeAllocationPlan(exitAmountBtc, excludeContractUIDs, passOverDust: false, largestFirst: true, pool, keepLockMinimum));
        }

        /// <summary>
        /// Whether a plan for a block at <paramref name="height"/> draws a lock on a watched vault whole or leaves it at least
        /// the vault's smallest position (Globals.VaultRemainderMinimumHeight; BtcVaultLedger.LockRemainderRefusal).
        /// </summary>
        private static bool KeepsLockMinimum(long height) => height >= Globals.VaultRemainderMinimumHeight;

        /// <summary>
        /// Whether a plan leaves a lock on a watched vault with at least a satoshi and less than the vault's smallest
        /// position, judged on what each lock holds in <paramref name="pool"/> (consensus refuses such a draw).
        /// </summary>
        private static bool LeavesLockRemainder(List<PoolUnlockAllocation> plan, List<VBTCBridgeLockState> pool)
        {
            var held = pool.GroupBy(l => l.LockId, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            foreach (var a in plan)
                if (held.TryGetValue(a.LockId, out var lockRec)
                    && Attestation.BtcVaultLedger.LockRemainderRefusal(lockRec, a.UnlockAmount) != null)
                    return true;
            return false;
        }

        /// <summary>Pairs of vaults one search tries at most before it plans on more vaults (each pair is three plans in memory).</summary>
        private const int MaxPairsTried = 16;

        /// <summary>
        /// The locks a plan may draw on, oldest first, read once for every plan one search tries. Locks of the same time are
        /// in one order on every node (lock height, then id), not in the order this node's store holds them: the search is
        /// bounded (MaxSmallLocksSearched), so the order can decide whether a plan is found, and the caster's plan and the
        /// refund rule (UnlockBlockedByMinimums) read the locks in this one order.
        /// </summary>
        private static List<VBTCBridgeLockState> Pool() =>
            (VBTCBridgeLockState.GetAvailableLocksFIFO() ?? new List<VBTCBridgeLockState>())
                .OrderBy(l => l.LockTimestamp).ThenBy(l => l.LockBlockHeight).ThenBy(l => l.LockId, StringComparer.Ordinal).ToList();

        /// <summary>
        /// What each vault's locks hold for a plan (locks a plan can name, in whole satoshis), vaults in the order of their
        /// oldest lock, leaving out <paramref name="leftOut"/>.
        /// </summary>
        private static List<(string Vault, decimal Total)> VaultTotals(HashSet<string> leftOut, List<VBTCBridgeLockState> pool) =>
            pool
                .Where(l => !leftOut.Contains(l.SmartContractUID) && Nameable(l.LockId) && NameableText(l.SmartContractUID))
                .GroupBy(l => l.SmartContractUID, StringComparer.Ordinal)
                .Select(g => (g.Key, g.Sum(l => Math.Round(l.RemainingAmount, 8, MidpointRounding.ToZero))))
                .ToList();

        /// <summary>
        /// Plans on as few vaults as can pay, each set's locks tried as <see cref="PlanCandidates"/> tries the pool: one
        /// vault alone, for each vault whose locks hold the whole amount (and at least its minimum part,
        /// <paramref name="minOf"/>), vaults in the order of their oldest lock; then pairs of vaults that hold the amount
        /// between them and whose minimums fit in it, largest first, at most <see cref="MaxPairsTried"/> (an unlock's
        /// minimum differs by vault, so the two largest may not both reach theirs while another pair can); then the vaults
        /// that hold the most, largest first, until together they hold the amount (no fewer vaults can). An exit to
        /// Bitcoin pays a miner fee for each vault it draws on, and an unlock leaves its recipient a position on each: the
        /// plan followed the queue across vaults when fewer could pay it, and the holder paid a fee a vault.
        /// </summary>
        private static IEnumerable<List<PoolUnlockAllocation>?> FewVaultCandidates(decimal amountBtc, HashSet<string> leftOut, List<VBTCBridgeLockState> pool, Func<string, decimal> minOf, bool keepLockMinimum = false)
        {
            var totals = VaultTotals(leftOut, pool);
            IEnumerable<List<PoolUnlockAllocation>?> On(ICollection<string> vaults) =>
                PlanCandidates(amountBtc, new HashSet<string>(leftOut.Concat(totals.Select(t => t.Vault).Where(v => !vaults.Contains(v))), StringComparer.Ordinal), pool, keepLockMinimum);
            foreach (var (vault, total) in totals)
            {
                if (total < amountBtc || amountBtc < minOf(vault)) continue;
                foreach (var candidate in On(new[] { vault }))
                    yield return candidate;
            }
            var minimum = totals.ToDictionary(t => t.Vault, t => minOf(t.Vault), StringComparer.Ordinal);
            var byTotal = totals.OrderByDescending(t => t.Total).ToList(); // stable: equal totals keep queue order
            var pairs = 0;
            for (var i = 0; i < byTotal.Count && pairs < MaxPairsTried; i++)
                for (var j = i + 1; j < byTotal.Count && pairs < MaxPairsTried; j++)
                {
                    if (byTotal[i].Total + byTotal[j].Total < amountBtc) break; // the rest are smaller still
                    if (byTotal[i].Total >= amountBtc && amountBtc >= minimum[byTotal[i].Vault]) break; // the vault alone was tried
                    if (minimum[byTotal[i].Vault] + minimum[byTotal[j].Vault] > amountBtc) continue;
                    pairs++;
                    foreach (var candidate in On(new[] { byTotal[i].Vault, byTotal[j].Vault }))
                        yield return candidate;
                }
            var fewest = new List<string>();
            decimal held = 0M;
            foreach (var (vault, total) in byTotal)
            {
                if (held >= amountBtc) break;
                fewest.Add(vault);
                held += total;
            }
            if (fewest.Count > 2 && held >= amountBtc)
                foreach (var candidate in On(fewest))
                    yield return candidate;
        }

        /// <summary>
        /// The bytes a plan's allocations take in a transaction, measured as they are carried: serialized into Data, and
        /// Data escaped again where the transaction's size is measured. A lock id of quotes or backslashes takes four bytes
        /// a character there, and a hundred such locks went over the cap (fifth review, round 29).
        /// </summary>
        internal static int PlanBytes(List<PoolUnlockAllocation> plan) =>
            JsonConvert.SerializeObject(JsonConvert.SerializeObject(plan)).Length;

        /// <summary>Room for allocations in one transaction under the 30 KB cap, after its votes and other fields.</summary>
        internal const int MaxPlanBytes = 24_000;

        private static List<PoolUnlockAllocation>? Fitting(List<PoolUnlockAllocation>? plan) =>
            plan != null && PlanBytes(plan) <= MaxPlanBytes ? plan : null;

        private static List<PoolUnlockAllocation>? ComputeAllocationPlan(decimal exitAmountBtc, HashSet<string>? excludeContractUIDs, bool passOverDust, bool largestFirst, List<VBTCBridgeLockState>? pool = null, bool keepLockMinimum = false)
        {
            var watched = new Dictionary<string, bool>(StringComparer.Ordinal);
            bool Watched(string vault) => watched.TryGetValue(vault, out var w) ? w : watched[vault] = Attestation.BtcAttestBalance.IsAttestedVault(vault);
            var available = pool ?? Pool();
            if (available != null && largestFirst)
                available = available.OrderByDescending(l => l.RemainingAmount).ToList();
            if (available == null || available.Count == 0)
                return null;

            var allocations = new List<PoolUnlockAllocation>();
            decimal remaining = exitAmountBtc;

            foreach (var lockRec in available)
            {
                if (remaining <= 0) break;

                // Skip locks belonging to excluded contracts
                if (excludeContractUIDs != null && excludeContractUIDs.Contains(lockRec.SmartContractUID))
                    continue;

                // A lock whose id or vault cannot be named in a transaction consensus takes (from the path-audit rules:
                // printable ASCII, no spaces around, not blank) is left out: a lock made before those rules with such an
                // id refused every plan that reached it, freezing all unlocks and exits until H2 (fifth review, round 26).
                if (!Nameable(lockRec.LockId) || !NameableText(lockRec.SmartContractUID))
                    continue;
                if (passOverDust && lockRec.RemainingAmount < PlanDustBtc)
                    continue;

                // Whole satoshis, as consensus takes them from the path-audit rules: a lock made before amounts were held
                // to 8 places (VX-01) is drawn down to its last whole satoshi (round 16).
                var lockHolds = Math.Round(lockRec.RemainingAmount, 8, MidpointRounding.ToZero);
                decimal useAmount = Math.Min(remaining, lockHolds);
                // A lock on a watched vault is drawn whole or keeps the vault's smallest position (from
                // Globals.VaultRemainderMinimumHeight): a draw that would leave it less is cut to leave exactly that, and
                // the rest is drawn from the next locks; a lock holding no more than that is drawn only whole.
                if (keepLockMinimum && lockHolds - useAmount > 0M && lockHolds - useAmount < Attestation.BtcVaultLedger.MinPositionBtc && Watched(lockRec.SmartContractUID))
                    useAmount = lockHolds - Attestation.BtcVaultLedger.MinPositionBtc;
                if (useAmount <= 0) continue;

                allocations.Add(new PoolUnlockAllocation
                {
                    LockId = lockRec.LockId,
                    UnlockAmount = useAmount,
                    SmartContractUID = lockRec.SmartContractUID
                });
                // More than one transaction can carry: measured as it is carried (the size cap is consensus's only
                // limit). A flat count of 100 refused a burn that needed more locks than that while they fit, and that
                // burn was never paid.
                if (allocations.Count > MaxPlanAllocations && PlanBytes(allocations) > MaxPlanBytes)
                    return null;

                remaining -= useAmount;
            }

            // Not enough pool liquidity (a plan short by any amount is refused by consensus; round 16). Under the lock
            // minimum the walk above can come up short where a plan exists (an earlier draw cut to leave the minimum where
            // a smaller one would have let a later lock be taken whole): what each lock keeps is then chosen for the whole.
            if (remaining > 0M)
                return keepLockMinimum ? KeepingLockMinimum(exitAmountBtc, available, excludeContractUIDs, passOverDust, Watched) : null;

            return allocations;
        }

        /// <summary>Watched locks at or below the minimum that <see cref="KeepingLockMinimum"/> considers drawing whole (the first, in order).</summary>
        private const int MaxSmallLocksSearched = 32;

        /// <summary>
        /// A plan on <paramref name="ordered"/> (the walk's locks, its exclusions and dust rule applied) that draws each lock
        /// on a watched vault whole or leaves it at least the vault's smallest position, found whenever one exists. Each
        /// lock is drawn whole or in part: in part, a lock of another vault gives any amount up to what it holds, a watched
        /// lock up to what it holds above the minimum, and a watched lock at or below the minimum nothing. Drawing a watched
        /// lock whole adds what it holds and lifts the most the rest can give by the minimum (or, at or below the minimum,
        /// by what it holds). So a plan exists exactly when some set of watched locks drawn whole holds no more than the
        /// amount and lifts the most the others give in part to at least the amount. Of the locks above the minimum the
        /// smallest are best (each lifts by the same minimum); the ones at or below it are chosen by an exact subset sum.
        /// The fewest locks above the minimum that can serve are drawn whole, the rest of the amount is drawn in part in the
        /// walk's order. Complete when the pool has at most <see cref="MaxSmallLocksSearched"/> watched locks at or below the
        /// minimum (beyond those, the later ones are only left alone). Deterministic, in whole satoshis. Null when no plan
        /// exists.
        /// </summary>
        private static List<PoolUnlockAllocation>? KeepingLockMinimum(decimal amountBtc, List<VBTCBridgeLockState> ordered, HashSet<string>? excludeContractUIDs,
            bool passOverDust, Func<string, bool> watched)
        {
            const decimal satsPerBtc = 100_000_000M;
            var minimum = (long)(Attestation.BtcVaultLedger.MinPositionBtc * satsPerBtc);
            if (amountBtc <= 0M || amountBtc * satsPerBtc != Math.Floor(amountBtc * satsPerBtc)) return null;
            var amount = (long)(amountBtc * satsPerBtc);
            var locks = ordered
                .Where(l => (excludeContractUIDs == null || !excludeContractUIDs.Contains(l.SmartContractUID))
                    && Nameable(l.LockId) && NameableText(l.SmartContractUID) && !(passOverDust && l.RemainingAmount < PlanDustBtc))
                .Select(l => (Lock: l, Sats: (long)Math.Floor(l.RemainingAmount * satsPerBtc), Watched: watched(l.SmartContractUID)))
                .Where(l => l.Sats > 0)
                .GroupBy(l => l.Lock.LockId, StringComparer.Ordinal).Select(g => g.First())
                .ToList();
            long InPart(int i) => !locks[i].Watched ? locks[i].Sats : Math.Max(0L, locks[i].Sats - minimum);
            var inPartAll = Enumerable.Range(0, locks.Count).Sum(InPart);
            var lift = amount - inPartAll; // what drawing locks whole must lift the most the others give in part by
            var large = Enumerable.Range(0, locks.Count).Where(i => locks[i].Watched && locks[i].Sats > minimum)
                .OrderBy(i => locks[i].Sats).ThenBy(i => i).ToList();
            var small = Enumerable.Range(0, locks.Count).Where(i => locks[i].Watched && locks[i].Sats <= minimum).Take(MaxSmallLocksSearched).ToList();

            // Exact subset sums of the small locks: reachedBy[sum] is the small lock that first reached it (-2 for none).
            var smallTotal = small.Sum(i => locks[i].Sats);
            var reachedBy = new int[smallTotal + 1];
            Array.Fill(reachedBy, -1);
            reachedBy[0] = -2;
            for (var j = 0; j < small.Count; j++)
                for (var sum = smallTotal; sum >= locks[small[j]].Sats; sum--)
                    if (reachedBy[sum] == -1 && reachedBy[sum - locks[small[j]].Sats] != -1)
                        reachedBy[sum] = j;

            long largeWhole = 0;
            for (var k = 0; k <= large.Count; k++)
            {
                if (k > 0) largeWhole += locks[large[k - 1]].Sats;
                if (largeWhole > amount) break;
                // The small locks drawn whole add s to both: lift - k x minimum <= s <= amount - largeWhole.
                var from = Math.Max(0L, lift - k * minimum);
                var to = Math.Min(amount - largeWhole, smallTotal);
                long smallSum = -1;
                for (var sum = from; sum <= to; sum++)
                    if (reachedBy[sum] != -1) { smallSum = sum; break; }
                if (smallSum < 0) continue;

                var whole = new HashSet<int>(large.Take(k));
                for (var sum = smallSum; sum > 0; sum -= locks[small[reachedBy[sum]]].Sats)
                    whole.Add(small[reachedBy[sum]]);
                var inPart = amount - largeWhole - smallSum;
                var plan = new List<PoolUnlockAllocation>();
                for (var i = 0; i < locks.Count; i++)
                {
                    long draw;
                    if (whole.Contains(i)) draw = locks[i].Sats;
                    else
                    {
                        draw = Math.Min(inPart, InPart(i));
                        inPart -= draw;
                    }
                    if (draw > 0)
                        plan.Add(new PoolUnlockAllocation { LockId = locks[i].Lock.LockId, UnlockAmount = draw / satsPerBtc, SmartContractUID = locks[i].Lock.SmartContractUID });
                }
                if (inPart == 0 && plan.Sum(a => a.UnlockAmount) == amountBtc) return plan;
            }
            return null;
        }

        /// <summary>
        /// The allocation plan for an unlock back to VFX. From the enforcement height it leaves out the locks of frozen
        /// vaults: consensus refuses them, and vBTC handed out on a frozen vault could never be moved. It leaves out a vault
        /// whose key cannot sign (BtcVaultKeys.CannotSignRefusal): vBTC handed out there could not be withdrawn or bridged. It also leaves out
        /// a watched vault whose ledger is full and does not name the destination: consensus refuses that credit
        /// (BtcVaultLedger.CreditRefusal, fourth review round 6). From Globals.VaultMinimumPositionHeight a watched vault
        /// whose share would leave the destination less than the vault's smallest position is left out too, and the plan
        /// made again without it (BtcVaultLedger.UnlockShareRefusal): consensus refuses that share. Null when no plan
        /// is left: a burn too small to give its destination a position is not paid from a watched vault.
        /// </summary>
        public static List<PoolUnlockAllocation>? ComputeUnlockAllocationPlan(decimal amountBtc, long height, string? destination = null, string? forBurn = null) =>
            Reserving(forBurn, height, pool => UnlockPlanOn(pool, amountBtc, height, destination));

        /// <summary>
        /// Whether no pool unlock can pay <paramref name="amountBtc"/> to <paramref name="destination"/> at
        /// <paramref name="height"/> because of the minimums alone (Globals.UnplannableBurnRefundHeight): on the committed
        /// locks, read the same on every node (never this node's mempool), the unlock plan finds none, while a plan that
        /// keeps no vault share or lock remainder minimum is found. False when the locks cannot pay it even so (the pool is
        /// short in total, or too fragmented for one transaction): that burn waits for liquidity, as before. The planner's
        /// search is the rule: a plan it does not find counts as none. The locks are read in the one order a caster plans
        /// on (<see cref="Pool"/>).
        /// </summary>
        /// <summary>
        /// Whether no exit plan on the committed locks pays <paramref name="amountBtc"/> to <paramref name="btcDestination"/>
        /// at <paramref name="height"/>: the plan as an exit is made, never the mempool's holds. Consensus from
        /// Globals.BridgeBurnOutcomeHeight (BridgeBurnRefundRules.NoPlanCanPay): any change to the exit planner is gated.
        /// </summary>
        public static bool NoExitPlanOnChain(decimal amountBtc, long height, string? btcDestination) =>
            ExitPlanOn(Pool(), amountBtc, null, height, btcDestination) == null;

        /// <summary>Whether no unlock plan (with the vaults' minimums) on the committed locks pays it there; consensus as above.</summary>
        public static bool NoUnlockPlanOnChain(decimal amountBtc, long height, string destination) =>
            UnlockPlanOn(Pool(), amountBtc, height, destination) == null;

        public static bool UnlockBlockedByMinimums(decimal amountBtc, long height, string destination)
        {
            var pool = Pool();
            return UnlockPlanOn(pool, amountBtc, height, destination) == null
                && UnlockPlanOn(pool, amountBtc, height, destination, minimums: false) != null;
        }

        private static List<PoolUnlockAllocation>? UnlockPlanOn(List<VBTCBridgeLockState> pool, decimal amountBtc, long height, string? destination, bool minimums = true)
        {
            var vaults = pool.Select(l => l.SmartContractUID).Distinct(StringComparer.Ordinal).ToList();
            var cannotSignAt = new Attestation.BtcVaultKeys.CannotSignAt(height);
            var leftOut = vaults
                .Where(c => Attestation.BtcLegacyFreeze.IsFrozen(c, height)
                    || destination != null && Attestation.BtcVaultLedger.CreditRefusal(SmartContractStateTrei.GetSmartContractState(c), destination) != null
                    || cannotSignAt.Refusal(c) != null)
                .ToHashSet(StringComparer.Ordinal);
            var keep = minimums && KeepsLockMinimum(height);
            if (destination == null || !minimums || height < Globals.VaultMinimumPositionHeight)
                return FewVaultCandidates(amountBtc, leftOut, pool, _ => 0M, keep).FirstOrDefault(p => p != null)
                    ?? PlanCandidates(amountBtc, leftOut.Count == 0 ? null : leftOut, pool, keep).FirstOrDefault(p => p != null);
            // As for an exit's parts: each kind of plan is tried, and a split moved between its vaults, before a vault whose
            // share is too small is left out.
            decimal MinOf(string vault) => Attestation.BtcVaultLedger.UnlockShareMinimum(vault, destination, height);
            List<string> TooSmall(List<PoolUnlockAllocation> plan) => plan.GroupBy(a => a.SmartContractUID, StringComparer.Ordinal)
                .Where(g => g.Sum(a => a.UnlockAmount) < MinOf(g.Key)).Select(g => g.Key).ToList();
            foreach (var (vault, total) in VaultTotals(leftOut, pool))
                if (total < MinOf(vault)) leftOut.Add(vault);
            foreach (var few in FewVaultCandidates(amountBtc, leftOut, pool, MinOf, keep))
            {
                if (few == null) continue;
                if (TooSmall(few).Count == 0) return few;
                if (RebalancedOrSplit(few, MinOf, pool, keep, height) is { } lifted && TooSmall(lifted).Count == 0) return lifted;
            }
            while (true)
            {
                List<PoolUnlockAllocation>? first = null;
                foreach (var candidate in PlanCandidates(amountBtc, leftOut, pool, keep))
                {
                    if (candidate == null) continue;
                    first ??= candidate;
                    if (TooSmall(candidate).Count == 0) return candidate;
                    if (RebalancedOrSplit(candidate, MinOf, pool, keep, height) is { } moved && TooSmall(moved).Count == 0) return moved;
                }
                if (first == null) return null;
                foreach (var vault in TooSmall(first)) leftOut.Add(vault); // each pass leaves out at least one more vault
            }
        }

        /// <summary>
        /// The allocation plan for an exit that pays Bitcoin. From the recording height an exit draws on one kind of
        /// vault only: older vaults (paid the earlier way, by the handling caster) or vaults the chain watches (paid by
        /// the transaction consensus pins). Older vaults go first while they may still pay, so that they empty before
        /// they are frozen at the enforcement height; from then on only watched vaults are used. A watched vault whose
        /// deposit address (of any key) is <paramref name="btcDestination"/> is left out: an exit paying a vault it draws
        /// on is refused, and a burn to such an address was refused at every attempt and never paid (fifth review,
        /// round 23).
        /// </summary>
        public static List<PoolUnlockAllocation>? ComputeExitAllocationPlan(decimal exitAmountBtc, HashSet<string>? excludeContractUIDs, long height, string? btcDestination = null, string? forBurn = null) =>
            Reserving(forBurn, height, pool => ExitPlanOn(pool, exitAmountBtc, excludeContractUIDs, height, btcDestination));

        /// <summary>
        /// The plan for an exit made again after a rewind while a payment signed for it may still confirm: exactly
        /// <paramref name="satsByVault"/> of each of those vaults, on whichever of their locks can give it
        /// (SignedRequestCarry.ExitPartsToKeep), and the rest of the amount of others, as any exit's. Null when one of them cannot now, or no others can.
        /// </summary>
        public static List<PoolUnlockAllocation>? ComputeExitPlanOn(IReadOnlyDictionary<string, long> satsByVault, decimal exitAmountBtc, HashSet<string>? excludeContractUIDs, long height, string? btcDestination = null, string? forBurn = null) =>
            Reserving(forBurn, height, pool =>
            {
                var cannotSignAt = new Attestation.BtcVaultKeys.CannotSignAt(height);
                var plan = new List<PoolUnlockAllocation>();
                foreach (var (vault, sats) in satsByVault.OrderBy(p => p.Key, StringComparer.Ordinal))
                {
                    if (cannotSignAt.Refusal(vault) != null) return null;
                    var own = PlanCandidates(sats / Attestation.BtcAttestBalance.SatsPerBtc, null, pool.Where(l => l.SmartContractUID == vault).ToList(), KeepsLockMinimum(height)).FirstOrDefault(p => p != null);
                    if (own == null) return null;
                    plan.AddRange(own);
                }
                var rest = exitAmountBtc - plan.Sum(a => a.UnlockAmount);
                if (rest == 0) return Fitting(plan);
                if (rest < 0 || ExitPlanOn(pool.Where(l => !satsByVault.ContainsKey(l.SmartContractUID)).ToList(), rest, excludeContractUIDs, height, btcDestination) is not { } others) return null;
                return Fitting(plan.Concat(others).ToList());
            });

        private static List<PoolUnlockAllocation>? ExitPlanOn(List<VBTCBridgeLockState> pool, decimal exitAmountBtc, HashSet<string>? excludeContractUIDs, long height, string? btcDestination)
        {
            var keep = KeepsLockMinimum(height);
            if (!Attestation.BtcAttestRules.Recording(height))
                return PlanCandidates(exitAmountBtc, excludeContractUIDs, pool, keep).FirstOrDefault(p => p != null);

            var contracts = pool.Select(l => l.SmartContractUID).Distinct(StringComparer.Ordinal).ToList();
            // (One frozen for its code is passed over with the older ones: consensus refuses an exit that draws on it.)
            var watched = contracts.Where(c => Attestation.BtcAttestBalance.IsAttestedVault(c) && !Attestation.BtcLegacyFreeze.IsFrozenForItsCode(c, height)).ToHashSet(StringComparer.Ordinal);
            var older = contracts.Where(c => !watched.Contains(c)).ToHashSet(StringComparer.Ordinal);
            var paidTo = new HashSet<string>(StringComparer.Ordinal);
            if (!string.IsNullOrWhiteSpace(btcDestination) && Attestation.BtcCanonicalWithdrawal.TryDestinationScript(btcDestination, out var script))
                foreach (var vault in watched)
                    if (Attestation.BtcAttestStore.ScriptRowsForVault(vault).Any(k => k.ScriptHex == script))
                        paidTo.Add(vault);
            // A vault whose key cannot sign is left out: its part could never be paid, and the exit would wait out its
            // window and fail (and from BridgeAllocationsSignableHeight consensus refuses it).
            var cannotSignAt = new Attestation.BtcVaultKeys.CannotSignAt(height);
            var cannotSign = watched.Where(c => cannotSignAt.Refusal(c) != null).ToList();
            HashSet<string> Without(HashSet<string> kind) =>
                new HashSet<string>((excludeContractUIDs ?? new HashSet<string>()).Concat(kind).Concat(paidTo).Concat(cannotSign), StringComparer.Ordinal);

            if (!Attestation.BtcLegacyFreeze.Active(height))
            {
                var fromOlder = PlanCandidates(exitAmountBtc, Without(watched), pool, keep).FirstOrDefault(p => p != null);
                if (fromOlder != null) return fromOlder;
            }
            // A vault is never asked for less than a Bitcoin transaction can pay (the exit would be refused). A vault
            // whose share would be that small is left out and the plan made again without it: one small lock at the
            // front of the queue (a remnant, or one made on purpose) used to end the plan for every exit that reached it.
            // Each kind of plan is tried before a vault is left out: passing over dust could leave a vault's part under the
            // minimum that its dust would have lifted over it (round 28).
            var leftOut = Without(older);
            static List<string> TooSmall(List<PoolUnlockAllocation> plan) => plan.GroupBy(a => a.SmartContractUID, StringComparer.Ordinal)
                .Where(g => (long)(g.Sum(a => a.UnlockAmount) * Attestation.BtcAttestBalance.SatsPerBtc) < Attestation.BtcWithdrawals.MinExitPartSats)
                .Select(g => g.Key).ToList();
            // A vault whose locks hold less than the smallest part altogether can pay no part, and is left out from the
            // start. Vaults were left out by the share the first plan gave them, and one that could pay the whole exit
            // by itself was dropped with the vault that could not.
            static decimal MinPart(string _) => Attestation.BtcWithdrawals.MinExitPartSats / Attestation.BtcAttestBalance.SatsPerBtc;
            foreach (var (vault, total) in VaultTotals(leftOut, pool))
                if (total < MinPart(vault)) leftOut.Add(vault);
            // As few vaults as can pay it: a miner fee each.
            foreach (var few in FewVaultCandidates(exitAmountBtc, leftOut, pool, MinPart, keep))
            {
                if (few == null) continue;
                if (TooSmall(few).Count == 0) return few;
                if (RebalancedOrSplit(few, MinPart, pool, keep, height) is { } lifted && TooSmall(lifted).Count == 0) return lifted;
            }
            while (true)
            {
                List<PoolUnlockAllocation>? first = null;
                foreach (var candidate in PlanCandidates(exitAmountBtc, leftOut, pool, keep))
                {
                    if (candidate == null) continue;
                    first ??= candidate;
                    if (TooSmall(candidate).Count == 0) return candidate;
                    if (RebalancedOrSplit(candidate, MinPart, pool, keep, height) is { } moved && TooSmall(moved).Count == 0) return moved;
                }
                if (first == null) return null;
                foreach (var vault in TooSmall(first)) leftOut.Add(vault);
            }
        }

        /// <summary>
        /// A plan with a vault's part under its minimum (<paramref name="minOf"/>: an exit's smallest part, or what an
        /// unlock must give its destination there), made valid by moving the shortfall to that vault from another vault
        /// whose part stays at or above its own minimum. A plan of one vault's whole locks and a little of the next was
        /// given up although such a split existed (fifth review, round 29). The shortfall is taken from as many other
        /// vaults as it needs, each down to its own minimum and no further: one vault had to spare it all, and three
        /// vaults of 30,000 sats could not pay an exit of 80,000 although 27,000, 27,000 and 26,000 could. The short vault
        /// draws on its planned locks first, then on its other locks in queue order: held to the locks already planned, a
        /// vault whose next lock would have lifted it was given up. Under the lock minimum (<paramref name="keepLockMinimum"/>)
        /// every lock the move touches is left nothing or at least the minimum: a donor lock that would keep less gives more,
        /// leaving it the minimum, and the short vault takes that too; a short vault's lock is topped up only so far. Moving
        /// exactly the shortfall left a donor lock under the minimum and the plan was given up. In whole satoshis. Null when
        /// no such move is found, or the plan would not fit one transaction.
        /// </summary>
        /// <summary>
        /// <see cref="Rebalanced"/>, and from Globals.BridgeBurnOutcomeHeight under the lock minimum, when that move finds
        /// nothing, an exact split of the plan's amount over its vaults (<see cref="ExactSplit"/>). Consensus from
        /// Globals.UnplannableBurnRefundHeight and BridgeBurnOutcomeHeight (the refund rules read the plans): any change here
        /// is gated.
        /// </summary>
        private static List<PoolUnlockAllocation>? RebalancedOrSplit(List<PoolUnlockAllocation> plan, Func<string, decimal> minOf, List<VBTCBridgeLockState> pool,
            bool keepLockMinimum, long height) =>
            Rebalanced(plan, minOf, pool, keepLockMinimum)
            ?? (keepLockMinimum && height >= Globals.BridgeBurnOutcomeHeight ? ExactSplit(plan, minOf, pool) : null);

        /// <summary>The most intervals a vault's, or the vaults', drawable totals are kept as: a fixed bound on the search.</summary>
        private const int MaxSplitIntervals = 256;

        /// <summary>
        /// The plan's amount split over its vaults, in their order, each share at least the vault's minimum or none, every
        /// watched lock drawn whole or left at least the smallest position. Moving a shortfall one way (<see cref="Rebalanced"/>)
        /// missed splits that draw a short vault's lock whole and give a donor less (vaults of 35,000, 60,000 and 35,000 for
        /// 95,186 with parts of at least 25,186: 35,000, 25,186 and 35,000). What a vault can be drawn exactly is a union of
        /// intervals, by <see cref="KeepingLockMinimum"/>'s own rule: some watched locks whole (the 32 smallest at or below the
        /// minimum and every one above it), the rest in part. The vaults' unions are combined and a share chosen for each,
        /// the earlier vaults keeping the most; each vault's draws are then made by <see cref="KeepingLockMinimum"/>. In whole
        /// satoshis, bounded by <see cref="MaxSplitIntervals"/>, deterministic. Null when no split is found.
        /// </summary>
        private static List<PoolUnlockAllocation>? ExactSplit(List<PoolUnlockAllocation> plan, Func<string, decimal> minOf, List<VBTCBridgeLockState> pool)
        {
            const decimal satsPerBtc = 100_000_000M;
            var amountBtc = plan.Sum(a => a.UnlockAmount);
            if (amountBtc <= 0M || amountBtc * satsPerBtc != Math.Floor(amountBtc * satsPerBtc)) return null;
            var amount = (long)(amountBtc * satsPerBtc);
            var minimum = (long)(Attestation.BtcVaultLedger.MinPositionBtc * satsPerBtc);
            var vaults = plan.Select(a => a.SmartContractUID).Distinct(StringComparer.Ordinal).ToList();
            var locksOf = new List<List<VBTCBridgeLockState>>();
            var ranges = new List<List<(long Low, long High)>>();
            foreach (var vault in vaults)
            {
                var watched = Attestation.BtcAttestBalance.IsAttestedVault(vault);
                var locks = pool.Where(l => l.SmartContractUID == vault && Nameable(l.LockId) && NameableText(l.SmartContractUID))
                    .GroupBy(l => l.LockId, StringComparer.Ordinal).Select(g => g.First())
                    .Select(l => (Lock: l, Sats: (long)Math.Floor(l.RemainingAmount * satsPerBtc))).Where(l => l.Sats > 0).ToList();
                locksOf.Add(locks.Select(l => l.Lock).ToList());
                long InPart(long sats) => !watched ? sats : Math.Max(0L, sats - minimum);
                var drawable = new List<(long, long)> { (0, locks.Sum(l => InPart(l.Sats))) };
                if (watched)
                {
                    var wholeOptions = locks.Where(l => l.Sats > minimum)
                        .Concat(locks.Where(l => l.Sats <= minimum).Take(MaxSmallLocksSearched)).ToList();
                    foreach (var (_, sats) in wholeOptions)
                        drawable = Merged(drawable.Concat(drawable.Select(r => (r.Item1 + sats, r.Item2 + sats - InPart(sats)))));
                }
                var least = (long)Math.Ceiling(minOf(vault) * satsPerBtc);
                // A share is none, or at least the vault's minimum.
                ranges.Add(Merged(drawable.Where(r => r.Item1 == 0).Select(_ => (0L, 0L))
                    .Concat(drawable.Where(r => r.Item2 >= least).Select(r => (Math.Max(r.Item1, least), r.Item2)))));
            }

            // Totals reachable by the first k vaults.
            var reach = new List<List<(long Low, long High)>> { new() { (0, 0) } };
            for (var k = 0; k < vaults.Count; k++)
                reach.Add(Merged(reach[k].SelectMany(a => ranges[k].Select(b => (a.Low + b.Low, Math.Min(a.High + b.High, amount))))
                    .Where(r => r.Item1 <= amount)));
            if (!reach[^1].Any(r => r.Low <= amount && amount <= r.High)) return null;

            // From the last vault back, the least share that leaves the rest reachable: the earlier vaults keep the most.
            var shares = new long[vaults.Count];
            var left = amount;
            for (var k = vaults.Count - 1; k >= 0; k--)
            {
                long? best = null;
                foreach (var (low, high) in ranges[k])
                    foreach (var (rLow, rHigh) in reach[k])
                    {
                        var from = Math.Max(low, left - rHigh);
                        var to = Math.Min(high, left - rLow);
                        if (from <= to && (best == null || from < best)) best = from;
                    }
                if (best == null) return null;
                shares[k] = best.Value;
                left -= best.Value;
            }
            if (left != 0) return null;

            var split = new List<PoolUnlockAllocation>();
            for (var k = 0; k < vaults.Count; k++)
            {
                if (shares[k] == 0) continue;
                var vault = vaults[k];
                if (KeepingLockMinimum(shares[k] / satsPerBtc, locksOf[k], null, passOverDust: false, v => Attestation.BtcAttestBalance.IsAttestedVault(v)) is not { } draws) return null;
                split.AddRange(draws);
            }
            if (split.Sum(a => a.UnlockAmount) != amountBtc || LeavesLockRemainder(split, pool)) return null;
            return PlanBytes(split) <= MaxPlanBytes ? split : null;

            static List<(long Low, long High)> Merged(IEnumerable<(long Low, long High)> intervals)
            {
                var merged = new List<(long Low, long High)>();
                foreach (var (low, high) in intervals.Where(r => r.Low <= r.High).OrderBy(r => r.Low).ThenBy(r => r.High))
                {
                    if (merged.Count > 0 && low <= merged[^1].High + 1) merged[^1] = (merged[^1].Low, Math.Max(merged[^1].High, high));
                    else merged.Add((low, high));
                }
                return merged.Count <= MaxSplitIntervals ? merged : merged.Take(MaxSplitIntervals).ToList();
            }
        }

        private static List<PoolUnlockAllocation>? Rebalanced(List<PoolUnlockAllocation> plan, Func<string, decimal> minOf, List<VBTCBridgeLockState> pool, bool keepLockMinimum = false)
        {
            const decimal sat = 0.00000001M;
            static decimal Up(decimal btc) => Math.Ceiling(btc / sat) * sat;
            static decimal Down(decimal btc) => Math.Floor(btc / sat) * sat;
            var available = pool
                .Where(l => Nameable(l.LockId) && NameableText(l.SmartContractUID)).ToList();
            var remaining = available
                .GroupBy(l => l.LockId, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => Math.Round(g.First().RemainingAmount, 8, MidpointRounding.ToZero), StringComparer.Ordinal);
            var byId = available.GroupBy(l => l.LockId, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            var moved = plan.Select(a => new PoolUnlockAllocation { LockId = a.LockId, UnlockAmount = a.UnlockAmount, SmartContractUID = a.SmartContractUID }).ToList();
            decimal Share(string vault) => moved.Where(a => a.SmartContractUID == vault).Sum(a => a.UnlockAmount);
            foreach (var small in moved.Select(a => a.SmartContractUID).Distinct(StringComparer.Ordinal).Where(v => Share(v) < minOf(v)).ToList())
            {
                var need = Up(minOf(small) - Share(small));
                var planned = moved.Where(a => a.SmartContractUID == small).Select(a => a.LockId).ToHashSet(StringComparer.Ordinal);
                var unplanned = available.Where(l => l.SmartContractUID == small && !planned.Contains(l.LockId) && remaining[l.LockId] > 0M)
                    .GroupBy(l => l.LockId, StringComparer.Ordinal).Select(g => g.First()).ToList();
                var room = moved.Where(a => a.SmartContractUID == small).Sum(a => (remaining.TryGetValue(a.LockId, out var r) ? r : a.UnlockAmount) - a.UnlockAmount)
                    + unplanned.Sum(l => remaining[l.LockId]);
                if (room < need) return null;
                var donors = moved.Select(a => a.SmartContractUID).Distinct(StringComparer.Ordinal)
                    .Where(v => v != small).Select(v => (Vault: v, Spare: Down(Share(v) - minOf(v)))).Where(d => d.Spare > 0M).ToList();
                if (donors.Sum(d => d.Spare) < need) return null;
                var take = need;
                foreach (var (donor, spare) in donors)
                {
                    var fromDonor = 0M;
                    // Under the lock minimum a donor lock keeps it, as the walk cuts a draw. The locks that can give without
                    // going under it give first; then a move that would leave a lock less takes more, down to leaving it
                    // exactly the minimum (or the lock untouched when it holds no more than that), within what the donor
                    // vault can spare; otherwise that lock gives nothing.
                    for (var pass = 0; pass < (keepLockMinimum ? 2 : 1); pass++)
                        foreach (var a in moved.Where(a => a.SmartContractUID == donor).Reverse())
                        {
                            var want = Math.Min(take, spare) - fromDonor;
                            if (want <= 0M) break;
                            var part = Math.Min(want, a.UnlockAmount);
                            if (keepLockMinimum && part > 0M && part < a.UnlockAmount && byId.TryGetValue(a.LockId, out var donorLock)
                                && Attestation.BtcVaultLedger.LockRemainderRefusal(donorLock, a.UnlockAmount - part) != null)
                            {
                                var larger = a.UnlockAmount - Math.Max(0M, remaining[a.LockId] - Attestation.BtcVaultLedger.MinPositionBtc);
                                part = pass == 1 && larger <= spare - fromDonor ? larger : 0M;
                            }
                            a.UnlockAmount -= part;
                            fromDonor += part;
                        }
                    take -= fromDonor;
                    if (take <= 0M) break;
                }
                if (take > 0M) return null;
                moved.RemoveAll(a => a.UnlockAmount <= 0M);
                // What was taken, the shortfall and any more a donor lock gave to keep the minimum, goes to the short vault.
                var give = need - take;
                // A short vault's lock is topped up to leave it nothing or at least the minimum too; the rest comes from its next lock.
                decimal Placed(string lockId, decimal drawn, decimal part) =>
                    keepLockMinimum && part > 0M && byId.TryGetValue(lockId, out var held)
                    && Attestation.BtcVaultLedger.LockRemainderRefusal(held, drawn + part) != null
                        ? Math.Max(0M, remaining[lockId] - Attestation.BtcVaultLedger.MinPositionBtc - drawn)
                        : part;
                var takers = moved.Where(a => a.SmartContractUID == small).Select(a => a.LockId).Concat(unplanned.Select(l => l.LockId)).ToList();
                decimal Drawn(string lockId) => moved.Where(a => a.LockId == lockId).Sum(a => a.UnlockAmount);
                var adds = new List<(string LockId, decimal Part)>();
                var left = give;
                foreach (var lockId in takers)
                {
                    if (left == 0M) break;
                    var drawn = Drawn(lockId);
                    var part = Placed(lockId, drawn, Math.Min(left, (remaining.TryGetValue(lockId, out var r) ? r : drawn) - drawn));
                    if (part <= 0M) continue;
                    adds.Add((lockId, part));
                    left -= part;
                }
                // Lock by lock in order can miss a split that takes one of the short vault's locks whole (it holds 20,000
                // and 10,000 with 5,000 drawn, and takes 10,000 more: the second whole, not 5,000 of each): what each of its
                // locks holds after the plan's draws is then searched exactly, as a walk that comes up short is.
                if (left != 0M && keepLockMinimum)
                {
                    var after = takers.Where(byId.ContainsKey).Select(lockId =>
                    {
                        var l = byId[lockId];
                        var drawn = Drawn(lockId);
                        return new VBTCBridgeLockState
                        {
                            LockId = l.LockId, SmartContractUID = l.SmartContractUID, OwnerAddress = l.OwnerAddress, Amount = l.Amount, AmountSats = l.AmountSats,
                            UnlockedAmount = l.UnlockedAmount + drawn, UnlockedAmountSats = l.UnlockedAmountSats + (long)Math.Round(drawn * 100_000_000M, 0, MidpointRounding.ToZero),
                            LockTimestamp = l.LockTimestamp, LockBlockHeight = l.LockBlockHeight, IsUnlocked = l.IsUnlocked, IsBlacklisted = l.IsBlacklisted,
                        };
                    }).ToList();
                    if (KeepingLockMinimum(give, after, null, passOverDust: false, vault => Attestation.BtcAttestBalance.IsAttestedVault(vault)) is { } spread)
                    {
                        adds = spread.Select(s => (s.LockId, s.UnlockAmount)).ToList();
                        left = 0M;
                    }
                }
                if (left != 0M) return null;
                foreach (var (lockId, part) in adds)
                {
                    if (moved.FirstOrDefault(a => a.LockId == lockId && a.SmartContractUID == small) is { } topped) topped.UnlockAmount += part;
                    else moved.Add(new PoolUnlockAllocation { LockId = lockId, UnlockAmount = part, SmartContractUID = small });
                }
            }
            // A move that leaves a lock on a watched vault less than its smallest position is not a plan consensus takes.
            if (keepLockMinimum && LeavesLockRemainder(moved, pool)) return null;
            return PlanBytes(moved) <= MaxPlanBytes ? moved : null;
        }

        /// <summary>
        /// Build, sign, and broadcast a VBTC_V2_BRIDGE_POOL_UNLOCK transaction.
        /// Called by the caster after consensus on a VfxExitBurned event.
        /// 
        /// The signerAddress is the local node's VFX address that will sign the TX.
        /// The vfxDestinationAddress is where the unlocked vBTC will be credited.
        /// </summary>
        public static async Task<(bool Success, string TxHashOrError)> CreateBridgePoolUnlockTx(
            string signerAddress,
            string vfxDestinationAddress,
            decimal totalAmount,
            string exitBurnTxHash,
            List<PoolUnlockAllocation> allocations,
            IReadOnlyList<CasterConsensusVote>? casterConsensusVotes = null,
            string? vfxCreditAddress = null)
        {
            try
            {
                var account = AccountData.GetSingleAccount(signerAddress);
                if (account == null)
                {
                    SCLogUtility.Log($"Account not found: {signerAddress}", "BridgePoolUnlockService.CreateBridgePoolUnlockTx()");
                    return (false, $"Account not found: {signerAddress}");
                }

                long totalAmountSats = (long)(totalAmount * 100_000_000M);

                // VfxCreditAddress, the address VfxDestinationAddress names, is what the unlock credits from
                // Globals.PoolUnlockCreditsAddressHeight; without it the payload is written as before.
                var txData = string.IsNullOrEmpty(vfxCreditAddress)
                    ? JsonConvert.SerializeObject(new
                    {
                        Function = "VBTCBridgePoolUnlock()",
                        TotalAmount = totalAmount,
                        TotalAmountSats = totalAmountSats,
                        VfxDestinationAddress = vfxDestinationAddress,
                        ExitBurnTxHash = exitBurnTxHash,
                        Allocations = allocations,
                        CasterConsensusVotes = casterConsensusVotes
                    })
                    : JsonConvert.SerializeObject(new
                    {
                        Function = "VBTCBridgePoolUnlock()",
                        TotalAmount = totalAmount,
                        TotalAmountSats = totalAmountSats,
                        VfxDestinationAddress = vfxDestinationAddress,
                        VfxCreditAddress = vfxCreditAddress,
                        ExitBurnTxHash = exitBurnTxHash,
                        Allocations = allocations,
                        CasterConsensusVotes = casterConsensusVotes
                    });

                // One transaction of this address waits at a time once nonces are enforced (AccountStateTrei.NonceForOwnTransaction).
                var (ownNonce, waits) = AccountStateTrei.NonceForOwnTransaction(signerAddress);
                if (waits != null)
                    return (false, waits);

                var poolUnlockTx = new Transaction
                {
                    Timestamp = TimeUtil.GetTime(),
                    FromAddress = signerAddress,
                    ToAddress = signerAddress,
                    Amount = VerifiedXCore.Services.LedgerIntegrityRules.SpellForNextBlock(0M, legacy: 0.00M),
                    Fee = VerifiedXCore.Services.LedgerIntegrityRules.SpellForNextBlock(0M, legacy: 0.00M),
                    Nonce = ownNonce,
                    TransactionType = TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK,
                    Data = txData
                };

                poolUnlockTx.Fee = VerifiedXCore.Services.LedgerIntegrityRules.SpellForNextBlock(0M, legacy: 0.00M);

                poolUnlockTx.Build();
                var txHash = poolUnlockTx.Hash;
                var privateKey = account.GetPrivKey;
                var publicKey = account.PublicKey;

                if (privateKey == null)
                {
                    SCLogUtility.Log($"Private key was null for account {signerAddress}", "BridgePoolUnlockService.CreateBridgePoolUnlockTx()");
                    return (false, $"Private key was null for account {signerAddress}");
                }

                var signature = VerifiedXCore.Services.SignatureService.CreateSignature(txHash, privateKey, publicKey);
                if (signature == "ERROR")
                {
                    SCLogUtility.Log($"TX Signature Failed for pool unlock", "BridgePoolUnlockService.CreateBridgePoolUnlockTx()");
                    return (false, "TX Signature Failed");
                }

                poolUnlockTx.Signature = signature;

                var result = await TransactionValidatorService.VerifyTX(poolUnlockTx);
                if (result.Item1)
                {
                    if (await TransactionData.SubmitOwnTransaction(poolUnlockTx, signerAddress, poolUnlockTx.Fee + poolUnlockTx.Amount) is { } notSent)
                    {
                        SCLogUtility.Log($"vBTC V2 Bridge Pool Unlock TX not sent: {notSent}", "BridgePoolUnlockService.CreateBridgePoolUnlockTx()");
                        return (false, notSent);
                    }

                    SCLogUtility.Log(
                        $"vBTC V2 Bridge Pool Unlock TX Success. TxHash: {poolUnlockTx.Hash}, Dest: {vfxDestinationAddress}, " +
                        $"TotalAmount: {totalAmount}, Allocations: {allocations.Count}, ExitBurn: {exitBurnTxHash}",
                        "BridgePoolUnlockService.CreateBridgePoolUnlockTx()");

                    return (true, poolUnlockTx.Hash);
                }
                else
                {
                    SCLogUtility.Log($"vBTC V2 Bridge Pool Unlock TX Verify Failed. Result: {result.Item2}", "BridgePoolUnlockService.CreateBridgePoolUnlockTx()");
                    return (false, $"TX Verify Failed: {result.Item2}");
                }
            }
            catch (Exception ex)
            {
                SCLogUtility.Log($"vBTC V2 Bridge Pool Unlock Error: {ex.Message}", "BridgePoolUnlockService.CreateBridgePoolUnlockTx()");
                return (false, $"Error: {ApiErrorText.For(ex)}");
            }
        }
    }
}
