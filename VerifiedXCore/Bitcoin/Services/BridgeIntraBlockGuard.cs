using Newtonsoft.Json.Linq;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Bitcoin.Services
{
    /// <summary>
    /// Per-block conflict tracking for bridge transactions. Transaction validation sees only
    /// persisted state, so two bridge transactions in ONE block that redeem the same Base burn, or
    /// draw on the same lock, each pass individually. Tracking what the block has already claimed
    /// lets validation reject the second one deterministically (mirrors the per-block nullifier and
    /// withdrawal-contract tracking).
    /// </summary>
    public static class BridgeIntraBlockGuard
    {
        public sealed class State
        {
            public HashSet<string> BurnHashes { get; } = new(StringComparer.Ordinal);
            public HashSet<string> LockIds { get; } = new(StringComparer.Ordinal);
            /// <summary>Exits the block has completed ("complete:" + burn) or failed ("fail:" + burn), from Globals.BridgeFailKeepsLocksHeight.</summary>
            public HashSet<string> ClosedExits { get; } = new(StringComparer.Ordinal);
            /// <summary>Sats the block's earlier bridge locks add to the pool, counted against the lock ceiling (BridgeLockCeiling).</summary>
            public long LockedSats { get; set; }
            /// <summary>The Bitcoin locked for vBTC.b in committed state, read once for the block (BridgeLockCeiling.LockedSats).</summary>
            public long? CommittedLockedSats { get; set; }
            /// <summary>The ids the block's earlier bridge locks are stored under, from Globals.BridgeLockIdClaimHeight, without
            /// regard to case: the store finds a lock whatever the case of its id (a lock's id is ASCII letters, digits, '-'
            /// and '_' from the path-audit rules), and a rule of the chain does not read a node's own collation.</summary>
            public HashSet<string> NewLockIds { get; } = new(StringComparer.OrdinalIgnoreCase);
            /// <summary>What each registered transaction claimed, by its hash, so a producer can give a replaced one's claims back.</summary>
            public Dictionary<string, Claims> ByTx { get; } = new(StringComparer.Ordinal);

            /// <summary>A copy to ask whether a transaction would be refused, without claiming anything here; what each transaction claimed is copied too, so one can be given back in the copy (Release).</summary>
            public State Clone()
            {
                var copy = new State { LockedSats = LockedSats, CommittedLockedSats = CommittedLockedSats };
                copy.BurnHashes.UnionWith(BurnHashes);
                copy.LockIds.UnionWith(LockIds);
                copy.ClosedExits.UnionWith(ClosedExits);
                copy.NewLockIds.UnionWith(NewLockIds);
                foreach (var (hash, claims) in ByTx)
                {
                    var c = new Claims { LockedSats = claims.LockedSats };
                    c.Burns.AddRange(claims.Burns);
                    c.LockIds.AddRange(claims.LockIds);
                    c.ClosedExits.AddRange(claims.ClosedExits);
                    c.NewLockIds.AddRange(claims.NewLockIds);
                    copy.ByTx[hash] = c;
                }
                return copy;
            }
        }

        /// <summary>The entries one transaction added to a <see cref="State"/>.</summary>
        public sealed class Claims
        {
            public List<string> Burns { get; } = new();
            public List<string> LockIds { get; } = new();
            public List<string> ClosedExits { get; } = new();
            public long LockedSats { get; set; }
            public List<string> NewLockIds { get; } = new();
        }

        private static Claims ClaimsOf(State state, Transaction tx)
        {
            var key = tx.Hash ?? "";
            if (!state.ByTx.TryGetValue(key, out var c)) state.ByTx[key] = c = new Claims();
            return c;
        }

        /// <summary>
        /// Gives back everything <paramref name="tx"/> claimed in <paramref name="state"/>: a producer that replaces a selected
        /// transaction (a higher fee for the same nonce) drops it from the block, and what it claimed (its burn, its locks, its
        /// room under the lock ceiling) must not keep its replacement, or another transaction, out.
        /// </summary>
        public static void Release(Transaction tx, State state)
        {
            if (tx == null || state == null || !state.ByTx.Remove(tx.Hash ?? "", out var c)) return;
            foreach (var b in c.Burns) state.BurnHashes.Remove(b);
            foreach (var id in c.LockIds) state.LockIds.Remove(id);
            foreach (var e in c.ClosedExits) state.ClosedExits.Remove(e);
            foreach (var id in c.NewLockIds) state.NewLockIds.Remove(id);
            state.LockedSats -= c.LockedSats;
        }

        /// <summary>The reason a second bridge lock of one id in a block is refused (a producer's fault, not this node's state).</summary>
        public const string LockIdClaimedPrefix = "Bridge lock id already taken within this block";

        /// <summary>The reason a second failure of one exit in a block is refused (a producer's fault, not this node's state).</summary>
        public const string ExitAlreadyFailedPrefix = "Bridge exit already failed within this block";

        /// <summary>The reason a completion and a failure of one exit in one block are refused (a producer's fault, not this node's state).</summary>
        public const string ExitAlreadyClosedPrefix = "Bridge exit already completed or failed within this block";

        public static bool AppliesTo(TransactionType type) =>
            type == TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK
            || type == TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC
            || type == TransactionType.VBTC_V2_BRIDGE_UNLOCK
            || type == TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC_FAIL
            || type == TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC_COMPLETE
            || type == TransactionType.VBTC_V2_BRIDGE_BURN_REFUND // claims its burn: an exit and a refund of one burn do not share a block
            || type == TransactionType.VBTC_V2_BRIDGE_LOCK;       // the block's locks together stay under the lock ceiling

        /// <summary>
        /// Registers the burn hash and lock IDs a bridge transaction claims. Returns false (with a
        /// reason) when the block has already claimed any of them. Non-bridge transactions pass through
        /// untouched, and so does unparseable data below <see cref="Globals.SameBlockReadsHeight"/>.
        /// </summary>
        public static (bool Ok, string Reason) TryRegister(Transaction tx, State state, long? height = null) => TryRegister(tx, state, height, null);

        /// <summary>
        /// <see cref="TryRegister(Transaction, State, long?)"/> with the Data read already as it reads it (<see cref="ReadData"/>,
        /// null when it does not read): the text is not read again. Null for <paramref name="read"/> reads it.
        /// </summary>
        internal static (bool Ok, string Reason) TryRegister(Transaction tx, State state, long? height, Read? read)
        {
            if (tx == null || state == null || !AppliesTo(tx.TransactionType)) return (true, "");
            if (read == null && string.IsNullOrWhiteSpace(tx.Data)) return (true, "");

            var at = height ?? ((Globals.LastBlock?.Height ?? -1) + 1);

            // From Globals.CanonicalReadsHeight Data is read with every string kept as written, as the transaction's own
            // rules read it: JObject.Parse turned a date-shaped lock id into a date in this node's time zone, so the locks a
            // block claimed, and whether two of them were one, depended on where the node ran. From Globals.SameBlockReadsHeight
            // too, whichever of the two comes first, and Data that does not read is then refused. What was read once for this
            // height (the block producer's facts) is taken as it is; otherwise the Data is read now.
            var r = read != null && VerifiedXCore.Data.CandidateFacts.SameRules(read.At, at) ? read : ReadOf(tx, at);
            if (r.Refusal is { } unreadable) return (false, unreadable);
            if (!r.Readable) return (true, "");

            // Bridge locks claim room under the ceiling: the block's locks together stay under it (BridgeLockCeiling, from
            // Globals.SeatRolesHeight). From Globals.BridgeLockIdClaimHeight they also claim the id they are stored under,
            // whatever its case: the second lock of an id in one block passed VerifyTX, which reads only stored locks,
            // and its apply then stored and debited nothing. Below both heights a lock passes as before.
            if (tx.TransactionType == TransactionType.VBTC_V2_BRIDGE_LOCK)
            {
                var lockId = r.LockId;
                if (lockId != null && state.NewLockIds.Contains(lockId))
                    return (false, $"{LockIdClaimedPrefix}: lock id {lockId} is taken by an earlier bridge lock of the block.");
                var sats = r.Sats;
                if (BridgeLockCeiling.Active(at))
                {
                    if (sats >= 0)
                    {
                        state.CommittedLockedSats ??= BridgeLockCeiling.LockedSats();
                        if (BridgeLockCeiling.Refusal(sats, at, state.LockedSats, state.CommittedLockedSats) is { } over) return (false, over);
                        state.LockedSats += Math.Max(0L, sats);
                        ClaimsOf(state, tx).LockedSats += Math.Max(0L, sats);
                    }
                }
                if (lockId != null)
                {
                    state.NewLockIds.Add(lockId);
                    ClaimsOf(state, tx).NewLockIds.Add(lockId);
                }
                return (true, "");
            }

            // A completion and a failure of one exit do not share a block, from Globals.BridgeFailKeepsLocksHeight: both are
            // judged on the exit as the block before left it, and from that height a failure gives its locks back for use,
            // so an exit completed (paid on Bitcoin) and failed in one block left its paid locks to be drawn again. The
            // second waits for the next block, where the exit's state decides it.
            if (tx.TransactionType == TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC_COMPLETE)
            {
                if (at < Globals.BridgeFailKeepsLocksHeight) return (true, "");
                var completed = r.BaseBurn;
                if (completed.Length == 0) return (true, "");
                if (state.ClosedExits.Contains("fail:" + completed) || !state.ClosedExits.Add("complete:" + completed))
                    return (false, $"{ExitAlreadyClosedPrefix}: burn {completed} is closed by an earlier transaction of the block.");
                ClaimsOf(state, tx).ClosedExits.Add("complete:" + completed);
                return (true, "");
            }

            // One failure per exit per block, from the path-audit rules. Each failure is judged on the exit's plan as the
            // block before left it; a second failure of the same part found the plan already trimmed by the first, so
            // nothing matched, and apply failed the whole exit - its paid part then re-exited and was paid again.
            if (tx.TransactionType == TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC_FAIL)
            {
                if (at < Globals.PathAuditRulesHeight) return (true, "");
                var failed = r.BaseBurn;
                if (failed.Length == 0) return (true, "");
                if (at >= Globals.BridgeFailKeepsLocksHeight && state.ClosedExits.Contains("complete:" + failed))
                    return (false, $"{ExitAlreadyClosedPrefix}: burn {failed} is closed by an earlier transaction of the block.");
                if (!state.BurnHashes.Add("fail:" + failed))
                    return (false, $"{ExitAlreadyFailedPrefix}: burn {failed} is failed by an earlier transaction of the block.");
                var failClaims = ClaimsOf(state, tx);
                failClaims.Burns.Add("fail:" + failed);
                if (at >= Globals.BridgeFailKeepsLocksHeight && state.ClosedExits.Add("fail:" + failed)) failClaims.ClosedExits.Add("fail:" + failed);
                return (true, "");
            }

            var burn = r.Burn;
            // From Globals.BridgeAllocationsDrawnHeight an Allocations array the typed reader cannot read refuses the
            // transaction, as the reader before Globals.BridgeAllocationsArrayHeight did by throwing: AllocatedLockIds read it
            // as no allocations, so a node with that rule took a block that every node without it refused.
            if (r.Unreadable)
                return (false, $"{UnreadableAllocationsPrefix}: its Allocations array cannot be read as allocations.");
            // From Globals.TypeDefinedFieldsHeight one that names a lock it does not draw on is refused, as the mempool refuses
            // it: the locks it names are claimed below and would keep out of the block the transactions that draw on them.
            // Which locks are claimed is unchanged.
            if (r.NamesLockNotDrawn is { } namesLockNotDrawn)
                return (false, namesLockNotDrawn);
            var lockIds = r.LockIds;

            // Check everything first, then register, so a rejected tx leaves the state untouched.
            // A transaction's hash and one of its burns named by position are the same burn too (#277).
            if (burn.Length > 0 && state.BurnHashes.Any(b => !b.StartsWith("fail:", StringComparison.Ordinal) && VerifiedXCore.Bitcoin.Models.VBTCBridgeConsumedBurn.Overlaps(b, burn)))
                return (false, $"Duplicate Base burn {burn} within block (already redeemed by an earlier bridge transaction).");
            foreach (var id in lockIds)
                if (state.LockIds.Contains(id))
                    return (false, $"Bridge lock {id} is already drawn on by an earlier bridge transaction within this block.");

            var claims = ClaimsOf(state, tx);
            if (burn.Length > 0 && state.BurnHashes.Add(burn)) claims.Burns.Add(burn);
            foreach (var id in lockIds) if (state.LockIds.Add(id)) claims.LockIds.Add(id);
            return (true, "");
        }

        /// <summary>
        /// The burn a bridge transaction redeems. An exit to Bitcoin redeems BaseBurnTxHash; before the path-audit rules
        /// the guard took ExitBurnTxHash first, a field the exit never reads, so one committee caster could give each copy
        /// of an exit its own made-up ExitBurnTxHash and spell BaseBurnTxHash differently: every copy passed, each drew its
        /// own locks, and only the first was recorded and paid (fifth review, round 13).
        /// </summary>
        public static string? RedeemedBurn(TransactionType type, JObject jobj, long height)
        {
            if (type == TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC && height >= Globals.PathAuditRulesHeight)
                return jobj["BaseBurnTxHash"]?.ToString();
            // A refund consumes BaseBurnTxHash and reads no other burn field.
            if (type == TransactionType.VBTC_V2_BRIDGE_BURN_REFUND)
                return jobj["BaseBurnTxHash"]?.ToString();
            return jobj["ExitBurnTxHash"]?.ToString() ?? jobj["BaseBurnTxHash"]?.ToString();
        }

        public static string NormalizeBurn(string? hash)
        {
            var h = (hash ?? string.Empty).Trim().ToLowerInvariant();
            if (h.StartsWith("0x", StringComparison.Ordinal)) h = h.Substring(2);
            return h;
        }

        /// <summary>
        /// From Globals.BridgeAllocationsArrayHeight: every lock a bridge transaction names, trimmed and lower-cased as the
        /// lock look-up matches them: each allocation's lock, read whatever the shape of Allocations, and the outer LockId
        /// (what a bridge unlock draws). Before it an object-shaped Allocations was claimed only by the outer LockId, which
        /// could name a made-up lock while the allocations drew a real one, so two exits in one block drew on one lock.
        /// Claiming both never takes fewer locks than before.
        /// </summary>
        public static List<string> AllocatedLockIds(JObject jobj)
        {
            var allocs = jobj["Allocations"];
            List<VerifiedXCore.Bitcoin.Models.PoolUnlockAllocation>? read = null;
            if (allocs != null)
            {
                try { read = allocs.ToObject<List<VerifiedXCore.Bitcoin.Models.PoolUnlockAllocation>>(); }
                catch (Exception ex) when (!VerifiedXCore.Data.StateData.IsOutOfMemory(ex)) { read = null; }
            }
            var ids = (read ?? new()).Select(a => a?.LockId).Append(jobj["LockId"]?.ToString());
            return ids.Select(NormalizeLockId).Where(id => id.Length > 0).Distinct(StringComparer.Ordinal).ToList();
        }

        /// <summary>The reason a bridge transaction with an Allocations array that cannot be read is refused in a block.</summary>
        public const string UnreadableAllocationsPrefix = "Bridge transaction refused";

        /// <summary>
        /// Whether Allocations is an array the typed reader cannot read (an element that is not an allocation, an amount
        /// that is not a number), read as <see cref="ExtractLockIds"/> reads it for apply. Any other shape is not this rule's.
        /// </summary>
        internal static bool UnreadableAllocations(JObject jobj)
        {
            if (jobj["Allocations"] is not JArray allocs) return false;
            try { allocs.ToObject<List<VerifiedXCore.Bitcoin.Models.PoolUnlockAllocation>>(); return false; }
            // Not what the array says: a pool that took it for unreadable deleted a transaction every other node takes.
            catch (Exception ex) when (!VerifiedXCore.Data.StateData.IsOutOfMemory(ex)) { return true; }
        }

        /// <summary>
        /// What <see cref="TryRegister(Transaction, State, long?)"/> reads of a bridge transaction's Data at <see cref="At"/>, read
        /// once (<see cref="ReadOf"/>) and kept as plain values, never the parsed document: the lock id and amount of a lock,
        /// the Base burn of a completion or a failure, and of the others the burn they redeem, whether their Allocations cannot be
        /// read, why they name a lock they do not draw on, and the locks they claim. <see cref="Readable"/> is false when the
        /// Data does not read; <see cref="Refusal"/> is then why the guard refuses it (from Globals.SameBlockReadsHeight), or null.
        /// </summary>
        internal sealed record Read(long At, bool Readable, string? LockId, long Sats, string BaseBurn, string Burn, bool Unreadable,
            string? NamesLockNotDrawn, IReadOnlyList<string> LockIds, string? Refusal = null);

        /// <summary>Reads <see cref="Read"/> from <paramref name="tx"/> at <paramref name="at"/>, each field only for the kind that reads it, as TryRegister reads it.</summary>
        internal static Read ReadOf(Transaction tx, long at)
        {
            var none = new Read(at, false, null, 0, "", "", false, null, Array.Empty<string>());
            if (ReadData(tx, at, out var refusal) is not { } jobj) return none with { Refusal = refusal };
            switch (tx.TransactionType)
            {
                case TransactionType.VBTC_V2_BRIDGE_LOCK:
                    string? lockId = null;
                    if (at >= Globals.BridgeLockIdClaimHeight)
                    {
                        try { lockId = jobj["LockId"]?.ToObject<string?>()?.Trim(); }
                        catch (Exception ex) when (ex is FormatException or InvalidCastException or ArgumentException or Newtonsoft.Json.JsonException) { lockId = null; }
                        if (string.IsNullOrEmpty(lockId)) lockId = null; // refused by the lock's own rules
                    }
                    long sats = 0;
                    if (BridgeLockCeiling.Active(at))
                    {
                        try { sats = jobj["AmountSats"]?.ToObject<long?>() ?? 0; }
                        catch (Exception ex) when (ex is FormatException or InvalidCastException or OverflowException or ArgumentException or Newtonsoft.Json.JsonException) { sats = -1; }
                    }
                    return none with { Readable = true, LockId = lockId, Sats = sats };
                case TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC_COMPLETE:
                case TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC_FAIL:
                    return none with { Readable = true, BaseBurn = NormalizeBurn(jobj["BaseBurnTxHash"]?.ToString()) };
                default:
                    // In TryRegister's order, each read only when the one before let it be reached.
                    var burn = NormalizeBurn(RedeemedBurn(tx.TransactionType, jobj, at));
                    if (at >= Globals.BridgeAllocationsDrawnHeight && UnreadableAllocations(jobj))
                        return none with { Readable = true, Burn = burn, Unreadable = true };
                    var namesLock = at >= Globals.TypeDefinedFieldsHeight ? NamesLockItDoesNotDrawRefusal(tx.TransactionType, jobj) : null;
                    if (namesLock != null)
                        return none with { Readable = true, Burn = burn, NamesLockNotDrawn = namesLock };
                    var lockIds = at >= Globals.BridgeAllocationsArrayHeight ? AllocatedLockIds(jobj) : ExtractLockIds(jobj, asApply: at >= Globals.PathAuditRulesHeight);
                    return none with { Readable = true, Burn = burn, LockIds = lockIds.ToArray() };
            }
        }

        /// <summary>
        /// A bridge transaction's Data as <see cref="TryRegister(Transaction, State, long?)"/> reads it at <paramref name="height"/> (from
        /// Globals.CanonicalReadsHeight or Globals.SameBlockReadsHeight every string kept as written), or null when it does not
        /// read: from Globals.SameBlockReadsHeight with <paramref name="refusal"/>, the guard's reason to refuse it.
        /// </summary>
        internal static JObject? ReadData(Transaction tx, long height, out string? refusal)
        {
            refusal = null;
            if (tx == null || !AppliesTo(tx.TransactionType) || string.IsNullOrWhiteSpace(tx.Data)) return null;
            var readAsJudged = height >= Globals.SameBlockReadsHeight;
            try { return height >= Globals.CanonicalReadsHeight || readAsJudged ? ConsensusData.ParseObjectNoDates(tx.Data) : JObject.Parse(tx.Data); }
            catch (Exception ex) when (!VerifiedXCore.Data.StateData.IsOutOfMemory(ex) && (!readAsJudged || VerifiedXCore.Data.StateData.IsTransactionDataFault(ex)))
            {
                if (readAsJudged) refusal = VerifiedXCore.Services.TransactionValidatorService.UnreadableDataPrefix + ex.Message;
                return null;
            }
        }

        /// <summary>
        /// Node-local (the mempool and the block builder): why <paramref name="tx"/> can never be in a block at
        /// <paramref name="height"/> (by default the next) because of its own Allocations array, which <see cref="TryRegister"/>
        /// refuses whatever else the block holds; null otherwise. A bridge refund or unlock does not read Allocations, so its
        /// own rules let such a transaction into the pool, where it waited unmined and was checked again for every block.
        /// </summary>
        public static string? UnreadableAllocationsRefusal(Transaction tx, long? height = null)
        {
            if (tx == null || !AppliesTo(tx.TransactionType) || string.IsNullOrWhiteSpace(tx.Data)) return null;
            if (tx.TransactionType is TransactionType.VBTC_V2_BRIDGE_LOCK or TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC_COMPLETE
                or TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC_FAIL) return null; // TryRegister reads no Allocations for these
            // Below the height the rule is not TryRegister's (its older reader throws on such an array instead).
            if ((height ?? ((Globals.LastBlock?.Height ?? -1) + 1)) < Globals.BridgeAllocationsDrawnHeight) return null;
            // Judged by TryRegister itself, against a block that claims nothing yet: for these types that refuses only a
            // transaction's own content, so the pool and the block read Data the same way.
            var (ok, reason) = TryRegister(tx, new State(), height);
            return !ok && reason.StartsWith(UnreadableAllocationsPrefix, StringComparison.Ordinal) ? reason : null;
        }

        /// <summary>The reason the mempool refuses a bridge burn refund that names locks.</summary>
        public const string RefundNamesLocksPrefix = "Bridge burn refund refused";

        /// <summary>The reason the mempool refuses a pool unlock or an exit to Bitcoin that names a lock it does not draw.</summary>
        public const string NamesLockItDoesNotDrawPrefix = "Bridge unlock or exit refused";

        /// <summary>
        /// The mempool and the block builder at every height, and a block from Globals.TypeDefinedFieldsHeight
        /// (<see cref="TryRegister"/>): why <paramref name="tx"/> names a lock for the block's guard to claim that it does not
        /// draw on, or null. <see cref="TryRegister"/> claims every lock a bridge transaction's
        /// Allocations and outer LockId name, so a transaction naming other holders' locks kept the exits drawing on them out
        /// of its block. Refused here:
        /// - a burn refund carrying Allocations or LockId: it draws on no lock and its own rules read neither field;
        /// - a pool unlock carrying an outer LockId: it draws on its allocations, and its own rules do not read that field;
        /// - an exit to Bitcoin whose outer LockId is not one of its allocations' locks: it draws on its allocations, and
        ///   its builder writes the first allocation's lock there;
        /// - a bridge unlock carrying Allocations: it draws on its LockId, and its rules and its builder never use them.
        /// None of these is sent by an honest caster. The fields are found as TryRegister finds them (its two readers differ
        /// only in how they read a date-shaped value). Below Globals.TypeDefinedFieldsHeight a block may carry them.
        /// </summary>
        public static string? NamesLockItDoesNotDrawRefusal(Transaction tx)
        {
            if (tx == null || string.IsNullOrWhiteSpace(tx.Data) || !NamesLocksOfItsOwn(tx.TransactionType))
                return null;
            JObject jobj;
            try { jobj = ConsensusData.ParseObjectNoDates(tx.Data); }
            catch (Exception ex) when (ex is Newtonsoft.Json.JsonException or ArgumentException)
            {
                return null; // data the guard cannot read claims no lock there; the transaction's own rules refuse it
            }
            return NamesLockItDoesNotDrawRefusal(tx.TransactionType, jobj);
        }

        private static bool NamesLocksOfItsOwn(TransactionType type) =>
            type is TransactionType.VBTC_V2_BRIDGE_BURN_REFUND or TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK
                or TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC or TransactionType.VBTC_V2_BRIDGE_UNLOCK;

        /// <summary>
        /// <see cref="NamesLockItDoesNotDrawRefusal(Transaction)"/> on Data already read (by <see cref="TryRegister"/>, for a
        /// block from Globals.TypeDefinedFieldsHeight).
        /// </summary>
        internal static string? NamesLockItDoesNotDrawRefusal(TransactionType type, JObject jobj)
        {
            if (!NamesLocksOfItsOwn(type)) return null;
            switch (type)
            {
                case TransactionType.VBTC_V2_BRIDGE_BURN_REFUND:
                    return jobj.ContainsKey("Allocations") || jobj.ContainsKey("LockId")
                        ? $"{RefundNamesLocksPrefix}: a refund draws on no lock and carries no Allocations or LockId."
                        : null;
                case TransactionType.VBTC_V2_BRIDGE_UNLOCK:
                    return jobj.ContainsKey("Allocations")
                        ? $"{NamesLockItDoesNotDrawPrefix}: a bridge unlock draws on its LockId and carries no Allocations."
                        : null;
                case TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK:
                    return jobj.ContainsKey("LockId")
                        ? $"{NamesLockItDoesNotDrawPrefix}: a pool unlock draws on its allocations and carries no outer LockId."
                        : null;
                default:
                {
                    // An exit without an Allocations array, or with one that cannot be read, is left to its own rules.
                    if (jobj["Allocations"] is not JArray allocations || UnreadableAllocations(jobj)) return null;
                    var outer = NormalizeLockId(jobj["LockId"]?.ToString());
                    if (outer.Length == 0) return null;
                    var drawn = (allocations.ToObject<List<VerifiedXCore.Bitcoin.Models.PoolUnlockAllocation>>() ?? new())
                        .Select(a => NormalizeLockId(a?.LockId)).ToHashSet(StringComparer.Ordinal);
                    return drawn.Contains(outer)
                        ? null
                        : $"{NamesLockItDoesNotDrawPrefix}: an exit's LockId {outer} is not one of the locks its allocations draw on.";
                }
            }
        }

        /// <summary>A lock id as the lock look-up matches it: trimmed, any case.</summary>
        public static string NormalizeLockId(string? lockId) => (lockId ?? string.Empty).Trim().ToLowerInvariant();

        public static List<string> ExtractLockIds(JObject jobj, bool asApply = false)
        {
            var ids = new List<string>();
            var allocs = jobj["Allocations"];
            // From the path-audit rules, as apply reads them (the typed reader matches a key in any case, and the last of
            // two spellings wins): "lockId" was not seen here, and two exits drew one lock in one block; the second was
            // paid without its draw (fifth review, round 16).
            if (asApply && allocs is JArray)
            {
                foreach (var a in allocs.ToObject<List<VerifiedXCore.Bitcoin.Models.PoolUnlockAllocation>>() ?? new())
                {
                    var id = a?.LockId?.Trim();
                    if (!string.IsNullOrEmpty(id)) ids.Add(id);
                }
                return ids.Distinct(StringComparer.Ordinal).ToList();
            }
            if (allocs is JArray arr)
            {
                foreach (var a in arr)
                {
                    var id = a?["LockId"]?.ToString()?.Trim();
                    if (!string.IsNullOrEmpty(id)) ids.Add(id);
                }
            }
            else
            {
                var single = jobj["LockId"]?.ToString()?.Trim();
                if (!string.IsNullOrEmpty(single)) ids.Add(single);
            }
            return ids.Distinct(StringComparer.Ordinal).ToList();
        }
    }
}
