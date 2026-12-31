using LiteDB;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Bitcoin.Attestation
{
    /// <summary>
    /// A bridge exit (vBTC.b burned on Base, Bitcoin paid out of the vaults whose locks back it) on vaults the chain
    /// watches (docs/PLAN-vBTC-Bitcoin-Attestation.md, 5.6). It takes the same path as a withdrawal: when the exit
    /// transaction is applied, the Bitcoin transaction for each vault it draws on is worked out from state and pinned;
    /// the vault's signers sign exactly that; Bitcoin showing it settles that vault's part, and the exit is complete
    /// when every part is. No caster builds a Bitcoin transaction, reports a transaction id, or fails an exit.
    ///
    /// What differs from a withdrawal:
    /// <list type="bullet">
    /// <item><b>Whole or not at all.</b> An exit that draws on several vaults is pinned on all of them in the same
    /// block, or on none. So an exit with nothing pinned has no signature anywhere and can be failed as a whole; an
    /// exit with pins will be paid in full. There is no state in which one part can be paid and another given up: a
    /// part voided while another is paid or pinned is fixed again on its own vault.</item>
    /// <item><b>Failed by rule.</b> An exit that could not be pinned within the expiry window is failed by every node
    /// at the same block: its locks are restored and its record marked failed, which lets the casters make it again
    /// from other locks. The caster-sent failure and completion transactions are refused for these exits.</item>
    /// <item><b>Nothing was escrowed on the ledger.</b> The locker was debited when it locked; the exit reserved the
    /// locks. So an exit that fails restores its locks instead of refunding anybody.</item>
    /// <item><b>Its fee is raised by rule.</b> An exit has no requester on this chain who could raise the Bitcoin fee
    /// of a part that is not confirming, and a pinned part cannot be given up. So the chain raises it: a part whose
    /// newest transaction has been unconfirmed for <see cref="BtcAttestRules.StuckPinBlocks"/> blocks gets a
    /// replacement at twice the fee rate, on the same coins, the fee taken out of the part's amount like any
    /// withdrawal's (<see cref="RaiseStuckExitFees"/>).</item>
    /// <item><b>The payout is added back to the vault's owner.</b> When a part is paid the vault's Bitcoin falls and no
    /// ledger row moves; the vBTC behind it was already debited once, at the lock. Without the add-back the owner's
    /// figure would fall a second time and that much of the vault's Bitcoin would belong to nobody.</item>
    /// </list>
    /// </summary>
    public static partial class BtcWithdrawals
    {
        /// <summary>The fee rate of a bridge exit's Bitcoin transaction, sat/vB: the one exits have always paid.</summary>
        public const long ExitFeeRate = 10;

        /// <summary>How many times the rule can double a part's fee rate that every part must be able to bear (10 to 160 sat/vB).</summary>
        public const int ExitPartBearsDoublings = 4;

        /// <summary>
        /// The least one vault may be asked to pay for an exit: the fee of the smallest transaction after the rule has
        /// doubled it <see cref="ExitPartBearsDoublings"/> times, and an output above dust (25,186 sats). It used to be
        /// the fee at 10 sat/vB and dust (2,086 sats): such a part could never have its fee raised, nobody can release
        /// or take over an exit's part, and so it held the coin it was fixed on (in a vault with one coin, the whole
        /// vault) for as long as Bitcoin asked more than 10 sat/vB, at the price of a 2,100-sat burn (second path
        /// audit, 14 October 2026).
        /// </summary>
        public static readonly long MinExitPartSats = BtcCanonicalWithdrawal.VSize(1) * ExitFeeRate * (1L << ExitPartBearsDoublings) + BtcCanonicalWithdrawal.DustSats;

        /// <summary>How the id of an exit's part begins, and no other withdrawal's.</summary>
        internal const string ExitRefStart = "exit:";

        /// <summary>
        /// The id of one vault's part of an exit. Keyed by the exit transaction and its block, so an exit made again
        /// after a failure has parts of its own (even if its transaction were to hash the same).
        /// </summary>
        public static string ExitRefOf(string exitTxHash, long exitVfxHeight, string scUID) => $"{ExitRefStart}{exitTxHash}@{exitVfxHeight}|{scUID}";

        public static string ExitRefOf(VBTCBridgeBtcExitState exit, string scUID) => ExitRefOf(exit.ExitTxHash, exit.ExitVfxHeight, scUID);

        /// <summary>Whether a part belongs to this attempt at the exit (and not to an earlier, failed one).</summary>
        private static bool IsPartOf(VaultWithdrawalRow part, VBTCBridgeBtcExitState exit) =>
            part.RequestHash == exit.ExitTxHash && part.RequestVfxHeight == exit.ExitVfxHeight;

        /// <summary>
        /// The reference the signing ceremony uses for one vault's part of an exit. The tracker, the signing records, the
        /// sessions and the pins all key on it, so it has to name one payment. An exit applied from
        /// Globals.BridgeExitFullReferenceHeight is named by its whole burn id. An earlier one keeps the reference it has
        /// been signed under (as the casters have always named it): the burn's first 16 characters, and for one of several
        /// burns in a Base transaction its position too (<see cref="Services.BaseBridgeService.BurnSigningPrefix"/>);
        /// without it the signers refused a positioned exit as not canonical (#290).
        /// </summary>
        public static string ExitSigningReference(VBTCBridgeBtcExitState exit, string scUID) =>
            ExitSigningReference(exit.BaseBurnTxHash, scUID, NamedByWholeBurn(exit));

        /// <summary>As above for the exit state holds for a burn; the short reference when it holds none.</summary>
        public static string ExitSigningReference(string burnHash, string scUID) =>
            VBTCBridgeBtcExitState.GetByBurnHash(burnHash) is { } exit ? ExitSigningReference(exit, scUID) : ExitSigningReference(burnHash, scUID, wholeBurn: false);

        private static string ExitSigningReference(string burnHash, string scUID, bool wholeBurn) =>
            $"{FROST.FrostSigningAuthorization.BtcExitPrefix}{(wholeBurn ? (burnHash ?? "").Trim() : Services.BaseBridgeService.BurnSigningPrefix(burnHash))}_{scUID[..Math.Min(8, scUID.Length)]}";

        /// <summary>Whether an exit's signing reference carries its whole burn id (<see cref="ExitSigningReference(VBTCBridgeBtcExitState, string)"/>).</summary>
        public static bool NamedByWholeBurn(VBTCBridgeBtcExitState exit) => exit.ExitVfxHeight >= Globals.BridgeExitFullReferenceHeight;

        internal static List<PoolUnlockAllocation> AllocationsOf(VBTCBridgeBtcExitState? exit)
        {
            return ReadAllocations(exit?.AllocationsJson);
        }

        /// <summary>
        /// A list of allocations as this node wrote it to an exit's record; empty when there is none. A list that does not
        /// read is a damaged row of this node (it wrote every one from a serialized list) and throws: read as empty, it made
        /// an exit on watched vaults an unwatched one here alone.
        /// </summary>
        private static List<PoolUnlockAllocation> ReadAllocations(string? json)
        {
            if (string.IsNullOrWhiteSpace(json)) return new List<PoolUnlockAllocation>();
            return VerifiedXCore.Data.NodeStateFaultException.OnRead("a bridge exit's recorded allocations",
                () => JsonConvert.DeserializeObject<List<PoolUnlockAllocation>>(json) ?? new List<PoolUnlockAllocation>());
        }

        /// <summary>
        /// What an exit gives back to its locks when it is failed, voided or returns a share: from
        /// <see cref="Globals.BridgeAllocationsDrawnHeight"/> only what it drew (<see cref="VBTCBridgeBtcExitState.DrawnAllocationsJson"/>).
        /// An exit recorded before <see cref="Globals.BridgeAllocationsArrayHeight"/> could hold a part whose lock was already
        /// drawn when it was applied; giving that part back took the amount off a draw someone else had made, and the lock
        /// could be drawn for it again. A row written before the drawn parts were kept (null) drew every part. Before the
        /// height, every part asked for, as before.
        /// </summary>
        internal static List<PoolUnlockAllocation> GivenBackAllocationsOf(VBTCBridgeBtcExitState? exit, long vfxHeight)
        {
            if (exit == null || vfxHeight < Globals.BridgeAllocationsDrawnHeight || exit.DrawnAllocationsJson == null) return AllocationsOf(exit);
            return ReadAllocations(exit.DrawnAllocationsJson);
        }

        /// <summary>The vault a lock belongs to, from the lock's own record (never from what a transaction says).</summary>
        private static string? VaultOfLock(PoolUnlockAllocation allocation) =>
            VBTCBridgeLockState.GetByLockId(allocation.LockId)?.SmartContractUID ?? allocation.SmartContractUID;

        private static long SatsOf(decimal btc) => (long)(btc * BtcAttestBalance.SatsPerBtc);

        /// <summary>What each vault pays for a set of allocations, in vault order.</summary>
        private static List<(string Vault, long Sats)> PartsOf(IEnumerable<PoolUnlockAllocation> allocations) =>
            allocations.Select(a => (Vault: VaultOfLock(a) ?? "", Sats: SatsOf(a.UnlockAmount)))
                .GroupBy(a => a.Vault, StringComparer.Ordinal)
                .OrderBy(g => g.Key, StringComparer.Ordinal)
                .Select(g => (g.Key, g.Sum(a => a.Sats)))
                .ToList();

        /// <summary>
        /// Whether a set of allocations is on watched vaults: true for all of them, false for none; null with the
        /// reason when they are mixed (never accepted: an exit is paid one way or the other).
        /// </summary>
        public static bool? ExitIsOnWatchedVaults(IEnumerable<PoolUnlockAllocation> allocations, out string? reason)
        {
            reason = null;
            var kinds = allocations.Select(a => BtcAttestBalance.IsAttestedVault(VaultOfLock(a))).Distinct().ToList();
            if (kinds.Count == 1) return kinds[0];
            if (kinds.Count == 0) return false;
            reason = "A bridge exit draws either on vaults the chain watches or on older vaults, not on both.";
            return null;
        }

        /// <summary>Whether the exit recorded for a burn is paid by pinned transactions (it draws on watched vaults).</summary>
        public static bool IsWatchedExit(VBTCBridgeBtcExitState? exit) =>
            exit != null && ExitIsOnWatchedVaults(AllocationsOf(exit), out _) == true;

        // ── Rules checked by VerifyTX ───────────────────────────────────────────────────────────────────────

        private static readonly string[] AllocationFields = { nameof(PoolUnlockAllocation.LockId), nameof(PoolUnlockAllocation.UnlockAmount), nameof(PoolUnlockAllocation.SmartContractUID) };

        /// <summary>
        /// Each allocation an object with the model's own field names, exactly. Apply's typed reader matches a key in any
        /// case and takes the last of two spellings, while the per-block guard and other rules read exact keys: one
        /// allocation could name a lock to the guard and draw another (fifth review, round 16).
        /// </summary>
        public static string? AllocationFieldsRefusal(JToken? allocations)
        {
            if (allocations is not JArray array) return null;
            foreach (var item in array)
            {
                if (item is not JObject obj) return "Each bridge allocation is an object.";
                foreach (var property in obj.Properties())
                    if (!AllocationFields.Contains(property.Name, StringComparer.Ordinal))
                        return $"A bridge allocation's fields are LockId, UnlockAmount and SmartContractUID, named exactly (not {property.Name}).";
            }
            return null;
        }

        /// <summary>Why a bridge exit transaction is refused under these rules; null when it is not refused here.</summary>
        public static string? ExitRefusal(Transaction tx, long? height = null)
        {
            try
            {
                if (tx == null || string.IsNullOrWhiteSpace(tx.Data)) return null;
                switch (tx.TransactionType)
                {
                    case TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC:
                    {
                        var data = JObject.Parse(tx.Data);
                        if (data["Allocations"] is JArray && AllocationFieldsRefusal(data["Allocations"]) is { } fields) return fields;
                        // From ExitHolderControlHeight a burn whose holder cancelled its exit is refunded, never exited.
                        if (data["BaseBurnTxHash"]?.Type == JTokenType.String
                            && ExitCancelledByHolder(data["BaseBurnTxHash"]!.ToObject<string>(), height ?? (Globals.LastBlock?.Height ?? 0) + 1))
                            return "The holder of this burn cancelled its exit: it is refunded, not exited.";
                        var allocations = data["Allocations"]?.ToObject<List<PoolUnlockAllocation>>();
                        if (allocations == null || allocations.Count == 0)
                        {
                            // The single-lock shape of the first bridge version draws no lock at apply, while its record
                            // names whatever contract it gives: one caster could have any older vault's signers pay a burn
                            // with no lock drawn (fifth review, round 14), and on a watched vault's lock it recorded an exit
                            // nobody could settle (round 12). No code has sent it since allocations came in: refused.
                            return "A bridge exit carries its allocations.";
                        }
                        var watched = ExitIsOnWatchedVaults(allocations, out var mixed);
                        if (watched == null) return mixed;
                        if (watched == false) return null;
                        // Each lock once, named by its own id, asked for no more than it holds: a lock's look-up trims and
                        // ignores case, and "L1" with "l1 " drew on one lock twice; the second draw failed at apply and
                        // the part was paid in full anyway (fourth review, round 11). Every watched exit is held to it,
                        // whatever the bridge's own gates.
                        var named = new HashSet<string>(StringComparer.Ordinal);
                        var burnUsed = VBTCBridgeConsumedBurn.IsBurnUsedAnywhere(data["BaseBurnTxHash"]?.ToObject<string?>()); // refused below as a repeat
                        foreach (var allocation in burnUsed ? new List<PoolUnlockAllocation>() : allocations)
                        {
                            var held = VBTCBridgeLockState.GetByLockId(allocation?.LockId ?? "");
                            if (allocation == null || held == null) return $"The exit names a lock that does not exist: {allocation?.LockId}";
                            if (!string.Equals(allocation.LockId, held.LockId, StringComparison.Ordinal))
                                return $"The exit names lock {held.LockId} as {allocation.LockId}; a lock is named by its own id.";
                            if (!named.Add(held.LockId)) return $"The exit draws on lock {held.LockId} twice.";
                            if (allocation.UnlockAmount <= 0M || allocation.UnlockAmount > held.RemainingAmount)
                                return $"The exit asks lock {held.LockId} for {allocation.UnlockAmount}; it holds {held.RemainingAmount}.";
                        }
                        // The allocations are the burn's amount exactly: a satoshi over was taken from the pool (round 14).
                        var total = data["TotalAmount"]?.ToObject<decimal?>();
                        var drawn = allocations.Where(a => a != null).Sum(a => a.UnlockAmount);
                        if (total == null || drawn != total.Value)
                            return $"The exit's allocations add up to {drawn}, not its total {total}.";
                        // In whole satoshis (round 15).
                        foreach (var amount in allocations.Where(a => a != null).Select(a => a.UnlockAmount).Append(total.Value))
                            if (VerifiedXCore.Bitcoin.Services.VBTCService.GetVbtcAmountError(amount, "a bridge exit") is { } fraction)
                                return fraction;
                        var destination = data["BtcDestination"]?.ToObject<string?>();
                        if (!BtcCanonicalWithdrawal.TryDestinationScript(destination, out var script))
                            return $"The exit's Bitcoin destination is not an address on this network: {destination}";
                        foreach (var (vault, sats) in PartsOf(allocations))
                        {
                            if (sats < MinExitPartSats)
                                return $"The exit asks vault {vault} for {sats} sats; a vault's part of an exit is at least {MinExitPartSats} sats (its Bitcoin fee and an output above dust).";
                            // As for a withdrawal: a payment to the vault's own address cannot be told from its change.
                            if (VaultKeyCheckReads.HasScript(vault, script)) // once per vault in a check
                                return $"The exit's Bitcoin destination is the deposit address of vault {vault}, which it would be paid from.";
                        }
                        return null;
                    }
                    case TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC_COMPLETE:
                        return IsWatchedExit(VBTCBridgeBtcExitState.GetByBurnHash(JObject.Parse(tx.Data)["BaseBurnTxHash"]?.ToObject<string?>() ?? ""))
                            ? "This bridge exit is completed by the chain when Bitcoin shows its transactions; no completion transaction is accepted."
                            : null;
                    case TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC_FAIL:
                        return IsWatchedExit(VBTCBridgeBtcExitState.GetByBurnHash(JObject.Parse(tx.Data)["BaseBurnTxHash"]?.ToObject<string?>() ?? ""))
                            ? $"This bridge exit is failed by the chain if it cannot be pinned within {VBTCWithdrawalRequest.EXPIRY_BLOCKS} blocks; no failure transaction is accepted."
                            : null;
                    default:
                        return null;
                }
            }
            // What the transaction says that cannot be read is refused; a fault of this node's own store is passed on (in a
            // block's apply the step fails and the block is flagged), never read as "not refused here".
            catch (Exception ex) when (!VerifiedXCore.Data.StateData.IsNodeLocalFault(ex))
            {
                return $"The bridge exit transaction could not be read: {ex.Message}";
            }
        }

        // ── Block application ───────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// An exit has just been applied (its locks reserved, its record written): record the part of every watched
        /// vault it draws on, and pin their Bitcoin transactions if all of them can be pinned now.
        /// </summary>
        public static void OnExitApplied(VBTCBridgeBtcExitState exit, long vfxHeight, LiteDatabase? db = null)
        {
            using var applying = new ApplyingPins(vfxHeight, db);
            try
            {
                if (!IsWatchedExit(exit)) return;
                var hasDestination = BtcCanonicalWithdrawal.TryDestinationScript(exit.BtcDestination, out var script);
                VaultWithdrawalRow? first = null;
                foreach (var (vault, sats) in PartsOf(AllocationsOf(exit)))
                {
                    var reference = ExitRefOf(exit, vault);
                    if (BtcAttestStore.Withdrawal(reference, db) != null) continue;
                    var row = new VaultWithdrawalRow
                    {
                        Ref = reference, SmartContractUID = vault, RequestHash = exit.ExitTxHash, Requester = "",
                        AmountSats = sats, FeeRate = StartingExitRate(exit, vfxHeight, db), RequestVfxHeight = vfxHeight,
                        State = VaultWithdrawalState.Waiting, IsBridgeExit = true, ExitBurnHash = exit.BaseBurnTxHash,
                        DestinationScriptHex = hasDestination ? script : "",
                        WaitingReason = hasDestination ? null : "the destination is not a Bitcoin address on this network",
                        MinPayoutShareSats = MinPayoutShare(exit.MinPayoutSats, sats, exit.AmountSats),
                    };
                    BtcAttestStore.SaveWithdrawal(row, db);
                    first ??= row;
                }
                if (first != null) TryPinExitCounted(first, vfxHeight, db);
            }
            catch (Exception ex)
            {
                VerifiedXCore.Data.StateData.NoteApplyStepFailed(vfxHeight, ex);
                ErrorLogUtility.LogError($"Recording bridge exit {exit?.BaseBurnTxHash} failed: {ex}", "BtcWithdrawals.OnExitApplied()");
            }
        }

        /// <summary>
        /// A part's share of the holder's least payout (Globals.ExitMinPayoutHeight): ceil(minimum x part / exit), so the shares
        /// together are at least the minimum. 0 when there is none.
        /// </summary>
        internal static long MinPayoutShare(long minPayoutSats, long partSats, long exitSats)
        {
            if (minPayoutSats <= 0 || partSats <= 0 || exitSats <= 0) return 0;
            var product = (System.Numerics.BigInteger)minPayoutSats * partSats;
            var share = System.Numerics.BigInteger.DivRem(product, exitSats, out var remainder);
            if (remainder > 0) share += 1;
            return (long)System.Numerics.BigInteger.Min(share, partSats);
        }

        /// <summary>
        /// <see cref="TryPinExit"/> for an exit tried on its own: just recorded, at the end of its window, or before a part of it is
        /// refunded. From Globals.CoinsInValueOrderHeight as a retry pass of one: what it reads counts for the block's budget, and once
        /// that is spent it is held back and tried again at the next block's start. Tried whatever the block had spent, each exit on a
        /// vault of many coins too young to spend cost every node a look at them, as many as a block carries. What one try
        /// reads is not kept for the next, which comes after the locks and refunds written in between.
        /// </summary>
        private static bool TryPinExitCounted(VaultWithdrawalRow anyPart, long vfxHeight, LiteDatabase? db, List<(string Ref, long UsedBefore)>? tried = null)
        {
            if (vfxHeight < Globals.CoinsInValueOrderHeight) return TryPinExit(anyPart, vfxHeight, db, tried);
            using (RetryReadsOnce(db))
            {
                BeginRowReads();
                return TryPinExit(anyPart, vfxHeight, db, tried);
            }
        }

        /// <summary>
        /// Pins every part of an exit, or none: the transactions are worked out for all of its vaults first, and
        /// recorded only if every one of them can be built from that vault's free coins. An exit already paying (a part
        /// pinned or paid) whose part was voided and fixed again (<see cref="VoidExitPart"/>) pins that part on its own.
        /// </summary>
        /// <remarks><paramref name="tried"/>, when given, is told each part tried and what the block's budget had counted before it.</remarks>
        private static bool TryPinExit(VaultWithdrawalRow anyPart, long vfxHeight, LiteDatabase? db, List<(string Ref, long UsedBefore)>? tried = null)
        {
            var parts = BtcAttestStore.ExitParts(anyPart.RequestHash, anyPart.RequestVfxHeight, db).OrderBy(p => p.Ref, StringComparer.Ordinal).ToList();
            if (parts.Count == 0) return false;
            // Its holder's cancel taken while a part was held (CancelExit): closed now, matched first, never fixed on coins.
            if (parts.Any(p => p.CancelRequestedAtVfxHeight != null && p.State is VaultWithdrawalState.Waiting or VaultWithdrawalState.Pinned))
                return ResolveExitCancel(anyPart, parts, vfxHeight, db);
            // A part paid already, by a transaction the chain had not seen an exit for (payment attribution), is settled by it;
            // the exit is then paying, and its other parts are fixed each as it can be.
            // From Globals.WithdrawalMatchBudgetHeight, with the block's budget spent, its parts are not even matched: held back.
            // Checking a standing mark can use the last unit for its vault. As in TryPin,
            // keep the admission decision from before that read. A held part still defers the exit.
            var triedInFull = MatchBudgeted(vfxHeight, db) && !parts.Any(p => MatchSpent(p.SmartContractUID, vfxHeight, db));
            // The first vault's booking read can spend the allowance for the whole exit.
            // Keep the admission above for every part. A missing mark or an unfinished read still holds the exit.
            if (parts.Any(p => triedInFull ? HeldForVaultTurn(p, vfxHeight, db) : MatchHeldBack(p, vfxHeight, db)))
            {
                foreach (var part in parts.Where(p => p.State == VaultWithdrawalState.Waiting)) NoteWaiting(part, PinBudgetWaitingReason, vfxHeight, db);
                return false;
            }
            // From the height an exit whose matching the budget had room for is tried in full, though its matching spent the rest:
            // every one of its parts is matched (and counted) before any is fixed, so none is fixed on coins while a payment Bitcoin
            // already shows pays it.
            if (parts.Where(p => p.State == VaultWithdrawalState.Waiting).Count(p => { VaultShortfall? figure = null; return ClaimRememberedPayment(p, vfxHeight, db, ref figure, evenIfSpent: triedInFull); }) > 0)
                parts = BtcAttestStore.ExitParts(anyPart.RequestHash, anyPart.RequestVfxHeight, db).OrderBy(p => p.Ref, StringComparer.Ordinal).ToList();
            // A part refunded by rule (Globals.ExitPartRefundHeight) has paid too: the exit is paying.
            // So has one whose burn is consumed, its payment dropped by a rewind and its part reopened after a void (read only then).
            var committed = parts.Any(p => p.State is VaultWithdrawalState.Pinned or VaultWithdrawalState.Settled || RefundedByRule(p))
                || parts.Any(p => p.ReopenedAtBitcoinHeight > 0) && BurnConsumedFromRule(anyPart.ExitBurnHash, vfxHeight);
            if (!committed && OpenParts(parts, vfxHeight, db).Any(p => p.State != VaultWithdrawalState.Waiting)) return false;
            // From Globals.CoinsInValueOrderHeight an exit is held back once the block's budget is spent, as a withdrawal is, and tried
            // again at the next block's start: read outside the budget, the exits waiting on a vault cost every node its coins
            // each. One just recorded, at the end of its window or about to be refunded too (TryPinExitCounted): none is failed
            // or refunded while held back (HeldBackUntried). From Globals.WithdrawalMatchBudgetHeight not one tried in full in a pass:
            // its own matching may have spent the rest of the budget (triedInFull; outside a pass it is never set).
            if (vfxHeight >= Globals.CoinsInValueOrderHeight && PinBudgetSpent(vfxHeight, db) && !triedInFull)
            {
                foreach (var part in parts.Where(p => p.State == VaultWithdrawalState.Waiting)) NoteWaiting(part, PinBudgetWaitingReason, vfxHeight, db);
                return false;
            }
            // Fixed on all of its vaults' coins or on none, so it waits as a whole for the turn of any of them.
            if (parts.Any(p => p.State == VaultWithdrawalState.Waiting && WaitsForCoinReads(p.SmartContractUID, vfxHeight, db)))
            {
                foreach (var part in parts.Where(p => p.State == VaultWithdrawalState.Waiting)) NoteWaiting(part, PinBudgetWaitingReason, vfxHeight, db, forCoinReads: true);
                return false;
            }

            var built = new List<(VaultWithdrawalRow Row, BtcCanonicalTx? Tx, string? Reason)>();
            foreach (var part in parts.Where(p => p.State == VaultWithdrawalState.Waiting))
            {
                tried?.Add((part.Ref, CountedByEveryTry));
                ChargePinWork(vfxHeight, PinTryCharge);
                ChargeVaultRead(part.SmartContractUID, vfxHeight, db);
                // A part reopened after its transactions were voided waits until the voiding spend is buried: its earlier
                // transaction is signed, and a rewind that drops that spend lets it confirm - a transaction on other coins
                // fixed meanwhile would pay it twice. A rewind during the wait brings the earlier one back instead.
                if ((committed || vfxHeight >= Globals.ExitPartTakeoverHeight) && VoidingSpendNotBuried(part, db))
                {
                    built.Add((part, null, $"its transaction was voided by a Bitcoin spend through block {part.ReopenedAtBitcoinHeight}; it is fixed again on other coins once that spend has {BtcAttestRules.ExitReopenBurialBlocks} blocks on it, so the voided transaction cannot also confirm"));
                    continue;
                }
                string? reason = "the destination is not a Bitcoin address on this network";
                // As for a withdrawal: not on a key that cannot sign (the exit then fails by rule and its locks are
                // restored), and leaving its share of the vault's shortfall in the vault.
                var cannotSign = CannotSignRead(part.SmartContractUID, db); // once per pass
                if (cannotSign != null) reason = cannotSign;
                // Nor to an address of the vault itself (a re-key can give it one after the exit was recorded).
                var ownVault = cannotSign == null ? OwnVaultDestination(part, vfxHeight, db) : null;
                if (ownVault != null) reason = ownVault;
                part.ShortfallShareSats = ShareLeftUnpaid(part, vfxHeight, db);
                var tx = string.IsNullOrEmpty(part.DestinationScriptHex) || cannotSign != null || ownVault != null
                    ? null
                    : BtcCanonicalWithdrawal.Build(part.SmartContractUID, part.DestinationScriptHex, PayableSats(part), part.FeeRate, vfxHeight, out reason, db);
                // MinExitPartSats is sized for one coin. A part is first pinned only if it bears the rule's doublings on the
                // coins it would really spend (which coins does not depend on the rate, so this is the transaction the last
                // raise would build): fixed on many small coins it could be raised fewer times or never, and nothing else
                // moves a pinned part. Not pinned, it waits, and the exit fails by rule and its locks come back. A part fixed
                // again while its exit is paying is pinned as it can be: it never expires, and pays once fees fall.
                // Nor below its share of the holder's least payout (Globals.ExitMinPayoutHeight), first pinned or fixed again
                // while its exit is paying: the exit then fails by rule and may be refunded, or the part waits and is refunded
                // (from Globals.ExitPartRefundHeight a part reopened after a void; from Globals.ExitPartUnpaidRefundHeight also
                // one never pinned, past the exit's window: RefundUnpaidExitParts).
                if (tx != null && part.MinPayoutShareSats > 0 && tx.DestinationSats < part.MinPayoutShareSats)
                {
                    reason = $"its transaction would pay {tx.DestinationSats} sats, below the {part.MinPayoutShareSats} sats of the holder's minimum payout that fall to this part";
                    tx = null;
                }
                // A part its holder set above the rule's starting rate needs to bear the rule's doublings from that rate only up to
                // where they reach from the rule's own (the holder chose to pay more at once).
                var bearRate = part.FeeRate > ExitFeeRate ? Math.Max(part.FeeRate, ExitFeeRate << ExitPartBearsDoublings) : part.FeeRate << ExitPartBearsDoublings;
                if (tx != null && !committed
                    && BtcCanonicalWithdrawal.Build(part.SmartContractUID, part.DestinationScriptHex, PayableSats(part), bearRate, vfxHeight, out var bears, db) == null)
                {
                    reason = $"on the {tx.Inputs.Count} coin(s) it would spend, its fee could not be raised to {bearRate} sat/vB ({bears})";
                    tx = null;
                }
                built.Add((part, tx, reason));
            }

            // An exit about to be fixed writes: what the pass kept is not read again, but for what its fixes do not change (from
            // Globals.CoinsInValueOrderHeight: the keys, sign checks and kept payments of every vault, and the coins of the vaults
            // none of its parts is fixed on, KeepAcrossWrites). One that waits on writes only why.
            var fixing = built.Any(b => b.Tx != null) && (committed || built.All(b => b.Tx != null));
            void Fixed(Action<HashSet<string>?> write)
            {
                if (!fixing) { write(null); return; }
                if (vfxHeight < Globals.CoinsInValueOrderHeight) { EndRowReads(); write(null); return; }
                var coinsOf = new HashSet<string>(StringComparer.Ordinal); // the vaults of the coins the fixes spend, as stored on them
                KeepAcrossWrites(built.Where(b => b.Tx != null).Select(b => b.Row.SmartContractUID).Distinct(StringComparer.Ordinal).ToList(), db,
                    () => write(coinsOf), coinsOf);
            }
            if (committed)
            {
                var any = false;
                Fixed(coinsOf =>
                {
                    foreach (var (row, tx, reason) in built)
                        if (tx == null) NoteWaiting(row, reason, vfxHeight, db);
                        else { Pin(row, tx, vfxHeight, db, coinsOf); any = true; }
                });
                return any;
            }
            if (built.Any(b => b.Tx == null))
            {
                foreach (var (row, tx, reason) in built)
                    NoteWaiting(row, tx == null ? reason : "the exit's other vaults cannot pay their parts yet", vfxHeight, db);
                return false;
            }
            Fixed(coinsOf =>
            {
                foreach (var (row, tx, _) in built)
                    Pin(row, tx!, vfxHeight, db, coinsOf);
            });
            return true;
        }

        /// <summary>
        /// Every <see cref="BtcAttestRules.TakeRetryBlocks"/> blocks: each pinned exit part whose newest transaction
        /// was fixed <see cref="BtcAttestRules.StuckPinBlocks"/> blocks ago or more gets a replacement at twice its fee
        /// rate (10, 20, 40 ... sat/vB, at most <see cref="MaxPins"/> transactions), on the same coins and with the
        /// larger fee taken out of the amount paid. A function of state and height: every node fixes the same
        /// transaction at the same block, and nobody decides anything. A part too small to bear the next fee keeps the
        /// transactions it has. Without this a part fixed at 10 sat/vB while Bitcoin asks for more would hold its
        /// coins and its locks for as long as that lasted, with the vBTC behind it already burned on Base.
        /// From ExitFeeWorkHeight a pass that did not fit continues in the following blocks.
        /// </summary>
        private static void RaiseStuckExitFees(long vfxHeight, LiteDatabase? db)
        {
            var inTurns = vfxHeight >= Globals.ExitFeeWorkHeight;
            var meta = inTurns ? BtcAttestStore.GetMeta(db) : null;
            if (vfxHeight % BtcAttestRules.TakeRetryBlocks != 0 && meta?.FeeRaises == null) return;
            var dueRows = inTurns ? FeeRaiseTurn(vfxHeight, meta, db) : FixedWithdrawal.DueForRaise(vfxHeight, db)
                .Where(r => r.Pays != null && DueAt(r) <= vfxHeight).OrderBy(r => r.Ref, StringComparer.Ordinal);
            foreach (var due in dueRows)
            {
                var raise = NextExitRaise(due, db);
                if (raise == null) continue; // the fee would leave too little to pay, passes the cap, or a coin is not there (a rewind)
                var (replacement, rate) = raise.Value;
                var row = FixedWithdrawal.RowOf(due.Ref, db);

                foreach (var earlier in row.Pins.Where(p => !p.Dead))
                    earlier.Superseded = true;
                row.Pins.Add(new VaultPin
                {
                    Txid = replacement.Txid, TxHex = replacement.TxHex, Inputs = replacement.Inputs, DestinationSats = replacement.DestinationSats,
                    ChangeSats = replacement.ChangeSats, FeeSats = replacement.FeeSats, FeeRate = rate, PinnedAtVfxHeight = vfxHeight,
                });
                BtcAttestStore.SaveWithdrawal(row, db);
                SCLogUtility.Log($"Bridge exit for burn {row.ExitBurnHash}: the part on vault {row.SmartContractUID} was unconfirmed for {BtcAttestRules.StuckPinBlocks} blocks; its Bitcoin fee is raised to {rate} sat/vB by rule, replacement {replacement.Txid} pinned ({replacement.FeeSats} sats, out of the amount paid).",
                    "BtcWithdrawals.RaiseStuckExitFees()");
            }
        }

        private static long DueAt(FixedWithdrawal row) =>
            row.Says.NewestAt + (row.IsSweep ? SweepStuckBlocks : BtcAttestRules.StuckPinBlocks);

        private const int RaisesPerBlock = 256, RaiseInputsPerBlock = 2_048;

        // Freeze the end of the pass. Each block reads the rows still fixed and due by that
        // height, so a part paid or replaced since the last block no longer takes a place.
        private static IEnumerable<FixedWithdrawal> FeeRaiseTurn(long height, AttestationMetaRow? meta, LiteDatabase? db)
        {
            var pass = meta?.FeeRaises ?? new FeeRaisePass { StartedAt = height };
            var due = FixedWithdrawal.DueForRaise(pass.StartedAt, db, pass, RaisesPerBlock + 1)
                .Where(r => RuleMayRaise(r) && DueAt(r) <= pass.StartedAt)
                .Select(r => (Row: r, Due: DueAt(r), Tag: BtcAttestStore.OrderTagOf(r.Ref)))
                .Where(x => x.Due > pass.DueAt || x.Due == pass.DueAt && string.CompareOrdinal(x.Tag, pass.AfterTag) > 0)
                .OrderBy(x => x.Due).ThenBy(x => x.Tag, StringComparer.Ordinal);
            int tried = 0, inputs = 0;
            foreach (var (row, at, tag) in due)
            {
                // Even an unsuccessful replacement reads its inputs. Leave the first that
                // did not fit for the next block, and advance past every attempt.
                // BuildReplacement never reads more than MaxInputs, even for an old row.
                var cost = Math.Min(row.NewestCoins.Count, BtcCanonicalWithdrawal.MaxInputs);
                if (tried == RaisesPerBlock || inputs + cost > RaiseInputsPerBlock)
                {
                    if (meta == null) throw new System.IO.IOException("Missing vault state for the fee raises.");
                    meta.FeeRaises = pass;
                    BtcAttestStore.SaveMeta(meta, db, placeOnly: true);
                    yield break;
                }
                tried++;
                inputs += cost;
                (pass.DueAt, pass.AfterTag) = (at, tag);
                yield return row;
            }
            if (meta?.FeeRaises == null) yield break;
            meta.FeeRaises = null;
            BtcAttestStore.SaveMeta(meta, db, placeOnly: true);
        }

        /// <summary>
        /// The replacement the rule would fix next on a pinned exit part (or sweep): twice its newest fee rate, on the same
        /// coins, the fee out of the amount paid. Null when there is none: the rate would pass the cap, the part has its
        /// most transactions, the fee would leave too little to pay, or a coin is not there. The one test both the raise
        /// (<see cref="RaiseStuckExitFees"/>) and the takeover of an exit part (StuckAtAnyRate) read, so the two
        /// cannot drift: a part is taken only when it can never be raised again. Told by what the part says in short, and one
        /// that can bear no more without its coins being read; <paramref name="coins"/>: those of its newest transaction, by a caller that has them.
        /// </summary>
        private static (BtcCanonicalTx Tx, long Rate)? NextExitRaise(FixedWithdrawal part, LiteDatabase? db, Dictionary<string, VaultCoinRow>? coins = null)
        {
            if (NextRuleRateOf(part) is not { } rate) return null;
            var replacement = BtcCanonicalWithdrawal.BuildReplacement(part.SmartContractUID, part.DestinationScriptHex, part.PayableSats, rate, part.NewestCoins, part.Ref, out _, db, coins);
            // Not below the part's share of the holder's least payout: the raises stop there (and the part may be taken).
            if (replacement != null && part.MinPayoutShareSats > 0 && replacement.DestinationSats < part.MinPayoutShareSats) return null;
            return replacement == null ? null : (replacement, rate);
        }

        /// <summary>The rate after <paramref name="pays"/> in the rule's raises: twice it, or null past the cap.</summary>
        private static long? NextRuleRateOf(FixedWithdrawal part) =>
            part.Says.LivePayments >= MaxPins || part.Pays is not { } pays || NextRuleRate(pays, part.IsSweep) is not { } rate
                || !BtcCanonicalWithdrawal.CanPayAtLeast(part.PayableSats, rate, part.NewestCoins.Count, part.MinPayoutShareSats) ? null : rate;

        /// <summary>Whether the rule may raise it once more, as far as it says itself: its coins are read only then.</summary>
        internal static bool RuleMayRaise(FixedWithdrawal row) => (row.IsBridgeExit || row.IsSweep) && NextRuleRateOf(row) != null;

        private static long? NextRuleRate(long pays, bool isSweep)
        {
            long rate;
            try { rate = checked(pays * 2); }
            catch (OverflowException) { return null; }
            return rate > (isSweep ? SweepMaxFeeRate : BtcCanonicalWithdrawal.MaxFeeRate) ? null : rate;
        }

        /// <summary>
        /// An exit whose holder's cancel was taken while a part of it was held (from Globals.WithdrawalMatchBudgetHeight, CancelExit), at its
        /// turn: every waiting part is matched to its vault's kept payments first, within the closes' allowance (<see cref="CloseAllowance"/>;
        /// while it is spent the exit stays held). When none was paid, the exit is cancelled as before (coins and locks back, the burn
        /// refunded). When one was, the exit is paying: every part not paid closes by rule and is refunded to the burner, and the burn
        /// as a whole is not. True when a part was settled.
        /// </summary>
        private static bool ResolveExitCancel(VaultWithdrawalRow anyPart, List<VaultWithdrawalRow> parts, long vfxHeight, LiteDatabase? db)
        {
            // Each waiting part on a large vault matched at its vault's turn first, and its mark standing (HeldForVaultTurn).
            if (parts.Any(p => ClosesSpent(vfxHeight, db, p.SmartContractUID)) || ChargingCloses(() => parts.Any(p => HeldForVaultTurn(p, vfxHeight, db))))
            {
                foreach (var part in parts.Where(p => p.State == VaultWithdrawalState.Waiting)) NoteWaiting(part, PinBudgetWaitingReason, vfxHeight, db);
                return false;
            }
            var exit = VBTCBridgeBtcExitState.GetByBurnHash(anyPart.ExitBurnHash ?? "");
            if (exit == null) return false;
            EndRowReads(); // the closes write as they go
            var paid = ChargingCloses(() =>
            {
                var any = false;
                foreach (var part in parts.Where(p => p.State == VaultWithdrawalState.Waiting).ToList())
                {
                    VaultShortfall? figure = null;
                    if (ClaimRememberedPayment(part, vfxHeight, db, ref figure, evenIfSpent: true)) any = true;
                }
                foreach (var part in parts) ChargeMatch(part.SmartContractUID, CloseCharge);
                return any;
            });
            parts = BtcAttestStore.ExitParts(anyPart.RequestHash, anyPart.RequestVfxHeight, db).OrderBy(p => p.Ref, StringComparer.Ordinal).ToList();
            var paidOnce = paid || parts.Any(p => p.State == VaultWithdrawalState.Settled) || PaidForOnce(exit, parts);
            if (!paidOnce)
            {
                CancelExitNow(exit, parts, vfxHeight, db);
                return false;
            }
            // Bitcoin has paid for the exit once (its burn consumed, a part refunded by rule or fixed on a live transaction): never
            // cancelled as a whole, or the burn would be neither exited nor refunded. Its open parts are closed by rule, each once, and
            // not while a part's voiding spend may still be dropped (its earlier transaction could then confirm as well).
            if (parts.Any(p => p.State is VaultWithdrawalState.Waiting or VaultWithdrawalState.Pinned && VoidingSpendNotBuried(p, db)))
            {
                foreach (var part in parts.Where(p => p.State == VaultWithdrawalState.Waiting)) NoteWaiting(part, PinBudgetWaitingReason, vfxHeight, db);
                return false;
            }
            // A part is refunded by rule to the exit's burner on Base (as RefundUnpaidExitParts requires one). With none recorded the cancel
            // is spent, and the parts not paid are fixed and paid as any paying exit's. So it is on a part whose own payment may still confirm.
            var unrefunded = parts.Where(p => string.IsNullOrEmpty(exit.BaseBurner) || AwaitsItsOwnPayment(p, parts, vfxHeight)).ToList();
            foreach (var part in unrefunded.Where(p => p.CancelRequestedAtVfxHeight != null))
            {
                part.CancelRequestedAtVfxHeight = null;
                BtcAttestStore.SaveWithdrawal(part, db);
            }
            if (string.IsNullOrEmpty(exit.BaseBurner)) return paid;
            var why = parts.Any(p => p.State == VaultWithdrawalState.Settled)
                ? "its holder cancelled the exit, and a payment Bitcoin showed paid another part of it first"
                : "its holder cancelled the exit after Bitcoin had paid for it once";
            foreach (var part in parts.Where(p => p.State is VaultWithdrawalState.Waiting or VaultWithdrawalState.Pinned && !RefundedByRule(p)).Except(unrefunded))
            {
                ReleasePinnedCoins(part, db);
                CloseWhatRestedOnItsOtherTransactions(part, null, vfxHeight, db);
                RefundPartByRule(part, exit, why, vfxHeight, db);
            }
            return true;
        }

        /// <summary>
        /// An exit that was never pinned and is past its window: its parts are closed, its locks restored (and left in
        /// use: nothing is wrong with them), and its record marked failed so that it can be made again. From
        /// <see cref="Globals.ExitPartTakeoverHeight"/> an exit whose part was voided after it had a transaction waits
        /// until the voiding spend is buried: that transaction is signed, and failed sooner its exit could be made again
        /// elsewhere and paid twice should a reorganisation drop the spend. Once it is buried the exit is fixed again on its
        /// vaults' free coins if they can pay it, and failed otherwise.
        /// </summary>
        private static void ExpireExit(VaultWithdrawalRow anyPart, long vfxHeight, LiteDatabase? db)
        {
            var exitTxHash = anyPart.RequestHash;
            // From ExitPartUnpaidRefundHeight a part closed as never payable can be refunded too, and it is left out of the open
            // parts: an exit with any part refunded is paying for good, never failed, or its burn could be exited again and that
            // part paid on top of its refund. Its parts still waiting are refunded by rule (RefundUnpaidExitParts).
            var allParts = BtcAttestStore.ExitParts(exitTxHash, anyPart.RequestVfxHeight, db);
            if (vfxHeight >= Globals.ExitPartUnpaidRefundHeight && allParts.Any(RefundedByRule)) return;
            var parts = OpenParts(allParts.OrderBy(p => p.Ref, StringComparer.Ordinal), vfxHeight, db);
            if (parts.Count == 0 || parts.Any(p => p.State != VaultWithdrawalState.Waiting)) return;
            // An exit whose burn is consumed was paid for once on Bitcoin: failed, its burn could be neither exited again nor refunded.
            // Its open parts are fixed again when their vaults have coins, or refunded by rule (RefundUnpaidExitParts); without a
            // burner it keeps waiting.
            if (BurnConsumedFromRule(anyPart.ExitBurnHash, vfxHeight)) return;
            if (vfxHeight >= Globals.ExitPartTakeoverHeight && parts.Any(p => p.ReopenedAtBitcoinHeight > 0))
            {
                if (parts.Any(p => VoidingSpendNotBuried(p, db))) return;
                if (TryPinExitCounted(anyPart, vfxHeight, db)) return; // buried: fixed again on its vault's free coins if it can be
                // The attempt can settle a part by a payment already seen and still pin nothing: judge the parts as they are now.
                parts = OpenParts(BtcAttestStore.ExitParts(exitTxHash, anyPart.RequestVfxHeight, db).OrderBy(p => p.Ref, StringComparer.Ordinal), vfxHeight, db);
                if (parts.Count == 0 || parts.Any(p => p.State != VaultWithdrawalState.Waiting)) return;
            }

            if (parts.Any(p => HeldBackUntried(p, vfxHeight))) return; // tried again before the block that would fail it
            if (parts.Any(p => CheckPaymentBeforeRefund(p, vfxHeight, db))) return;

            var why = $"it could not be pinned within {VBTCWithdrawalRequest.EXPIRY_BLOCKS} blocks ({string.Join("; ", parts.Select(p => $"{p.SmartContractUID}: {p.WaitingReason}"))})";
            foreach (var part in parts)
            {
                // A part reopened after a void (from ExitPartTakeoverHeight) closes void, so its vault sits out of exit
                // plans for a while as for any voided part (PausedByVoidedExit).
                OnClosingForTests?.Invoke(part, db);
                part.State = part.ReopenedAtBitcoinHeight > 0 && vfxHeight >= Globals.ExitPartTakeoverHeight ? VaultWithdrawalState.Void : VaultWithdrawalState.Expired;
                part.ClosedAtVfxHeight = vfxHeight;
                part.WaitingReason = why;
                BtcAttestStore.SaveWithdrawal(part, db);
            }

            var exit = VBTCBridgeBtcExitState.GetByBurnHash(parts[0].ExitBurnHash ?? "");
            if (exit == null || exit.IsComplete || !IsPartOf(parts[0], exit))
            {
                ErrorLogUtility.LogError($"Bridge exit {exitTxHash} expired but its record is not open; no locks restored.", "BtcWithdrawals.ExpireExit()");
                return;
            }
            // A part closed as never payable gave its locks back when it was voided; only the open parts' locks come back here.
            var openVaults = parts.Select(p => p.SmartContractUID).ToHashSet(StringComparer.Ordinal);
            VBTCBridgeLockState.RestoreUnlocks(GiveBacksOf(LessSharesGivenBack(GivenBackAllocationsOf(exit, vfxHeight).Where(a => vfxHeight < Globals.ExitPartTakeoverHeight || openVaults.Contains(VaultOfLock(a) ?? "")), allParts)), vfxHeight,
                outstandingByVault: OutstandingOnVaults(exit, allParts, vfxHeight));
            exit.IsComplete = true;
            exit.BtcTxHash = $"{VBTCBridgeBtcExitState.FailedMarkerPrefix}expired@{vfxHeight}";
            VBTCBridgeBtcExitState.Update(exit);
            SCLogUtility.Log($"Bridge exit for burn {exit.BaseBurnTxHash} failed by rule at block {vfxHeight}: {why}. Its locks were restored.", "BtcWithdrawals.ExpireExit()");
        }

        /// <summary>
        /// The parts of an exit still to be paid or failed. From <see cref="Globals.ExitPartTakeoverHeight"/> a part closed
        /// as never payable (<see cref="ClosedAsNeverPayable"/>) is finished: it does not stop the rest being fixed again or failed.
        /// </summary>
        private static List<VaultWithdrawalRow> OpenParts(IEnumerable<VaultWithdrawalRow> parts, long vfxHeight, LiteDatabase? db) =>
            vfxHeight >= Globals.ExitPartTakeoverHeight ? parts.Where(p => !ClosedAsNeverPayable(p, vfxHeight, db)).ToList() : parts.ToList();

        /// <summary>A part of an exit closed void and refunded to the burner by rule (Globals.ExitPartRefundHeight).</summary>
        /// <summary>The exit's cancel applied: every part cancelled, its coins and locks back, the record failed so the burn is refunded.</summary>
        private static void CancelExitNow(VBTCBridgeBtcExitState exit, List<VaultWithdrawalRow> allParts, long vfxHeight, LiteDatabase? db)
        {
            foreach (var part in allParts.OrderBy(p => p.Ref, StringComparer.Ordinal))
            {
                OnClosingForTests?.Invoke(part, db);
                part.State = VaultWithdrawalState.Cancelled;
                part.ClosedAtVfxHeight = vfxHeight;
                part.WaitingReason = "its holder cancelled the exit before any of its transactions could be signed";
                BtcAttestStore.SaveWithdrawal(part, db);
                ReleasePinnedCoins(part, db);
                CloseWhatRestedOnItsOtherTransactions(part, null, vfxHeight, db);
            }
            VBTCBridgeLockState.RestoreUnlocks(GiveBacksOf(LessSharesGivenBack(GivenBackAllocationsOf(exit, vfxHeight), allParts)), vfxHeight,
                outstandingByVault: OutstandingOnVaults(exit, allParts, vfxHeight));
            MarkExitCancelled(exit, vfxHeight);
            SCLogUtility.Log($"Bridge exit for burn {exit.BaseBurnTxHash} cancelled by its holder at block {vfxHeight}; its coins and locks came back, and the burn is refunded.", "BtcWithdrawals.CancelExit()");
        }

        private static bool RefundedByRule(VaultWithdrawalRow part) => part.ExitRefundedAtVfxHeight > 0;

        /// <summary>
        /// From Globals.ConsumedBurnExitRefundHeight: whether the exit's burn is consumed, so that Bitcoin has paid for it once (a
        /// settlement a rewind took back). Such an exit is paying for good: its open parts are refunded by rule, never failed.
        /// </summary>
        private static bool BurnConsumedFromRule(string? burn, long vfxHeight) =>
            vfxHeight >= Globals.ConsumedBurnExitRefundHeight && VBTCBridgeConsumedBurn.IsConsumed(burn);

        /// <summary>
        /// Whether Bitcoin has paid for an exit once, though no part is settled now: its burn consumed (a settlement a rewind took back),
        /// a part refunded by rule, or a part fixed on a transaction still live. Such an exit is never cancelled as a whole (ResolveExitCancel).
        /// </summary>
        private static bool PaidForOnce(VBTCBridgeBtcExitState exit, List<VaultWithdrawalRow> parts) =>
            VerifiedXCore.Bitcoin.Models.VBTCBridgeConsumedBurn.IsConsumed(parts.FirstOrDefault()?.ExitBurnHash ?? exit.BaseBurnTxHash) || parts.Any(RefundedByRule)
            || parts.Any(p => p.State == VaultWithdrawalState.Pinned && p.Pins.Any(pin => !pin.Dead && !pin.IsRelease));

        /// <summary>
        /// From Globals.ExitPartRefundHeight, every <see cref="BtcAttestRules.TakeRetryBlocks"/> blocks: a part of an exit
        /// that is paying (another part paid, pinned or refunded), voided and reopened, and still waiting
        /// <see cref="BtcAttestRules.ExitPartRefundBlocks"/> Bitcoin blocks after its voiding spend is buried, is tried once
        /// more on its vault's free coins; if they still cannot pay it, it is closed void, its locks are given back once
        /// (<see cref="GiveBackVoided"/>), and the chain records a refund of exactly its satoshis to the exit's burner
        /// (VBTCBridgeRefundState "{burn}#{vault}"). Its earlier transaction stays dead: a later rewind does not revive a
        /// closed part (ReviveVoidedExitParts takes only waiting ones), as a voided withdrawal whose requester was refunded
        /// stays closed. An exit recorded without a burner has nobody to refund and keeps waiting. A function of state and
        /// height: every node closes the same parts at the same block.
        /// From Globals.ExitPartUnpaidRefundHeight a part of a paying exit that was never pinned (its exit became paying when
        /// another part claimed a payment already made, ClaimRememberedPayment, and its own vault could not pay it, or not at
        /// its share of the holder's minimum payout) is taken the same way once it is past the exit's window
        /// (<see cref="VBTCWithdrawalRequest.EXPIRY_BLOCKS"/>): an exit that is paying is never failed by rule, so without this
        /// it waited for good with its locks drawn. It has no signed transaction, so there is no voiding spend to wait on. From
        /// Globals.SignedExitPaymentSettlesHeight it may have one from a chain that was left, where the payment that made its exit paying was
        /// signed: it then waits longer (<see cref="NeverFixedPartWaits"/>).
        /// </summary>
        private static void RefundUnpaidExitParts(long vfxHeight, LiteDatabase? db)
        {
            if (vfxHeight < Globals.ExitPartRefundHeight || vfxHeight % BtcAttestRules.TakeRetryBlocks != 0) return;
            var through = BtcAttestStore.GetMeta(db)?.EventsThroughHeight ?? 0;
            var neverPinnedToo = vfxHeight >= Globals.ExitPartUnpaidRefundHeight;
            using var apart = CountPinWorkApart(); // held back by each other alone: a burner's refund does not wait for as long as others keep the blocks' budgets spent
            UnpaidExit? read = null; // the parts of one exit follow each other: what is read of it is read once for all of them
            // From Globals.WithdrawalMatchBudgetHeight the waiting exit parts alone are read (the index on since when a row waits keeps them
            // apart): every waiting row read took 2.7 s of a 30th block at 360,000 of them. The same rows, in the same order.
            var waiting = vfxHeight >= Globals.WithdrawalMatchBudgetHeight ? BtcAttestStore.WaitingExitPartsBefore(long.MaxValue, db) : BtcAttestStore.WithdrawalsInState(VaultWithdrawalState.Waiting, db);
            foreach (var stranded in waiting
                         .Where(r => r.IsBridgeExit
                             && (r.ReopenedAtBitcoinHeight > 0
                                 ? through >= r.ReopenedAtBitcoinHeight + BtcAttestRules.ExitReopenBurialBlocks + BtcAttestRules.ExitPartRefundBlocks
                                 : neverPinnedToo && NeverPinnedPastItsWindow(r, vfxHeight)))
                         .OrderBy(r => r.Ref, StringComparer.Ordinal).ToList())
            {
                if (read?.StillHolds(stranded) != true || ReadExitForEachPartForTests) read = new UnpaidExit(stranded, vfxHeight, db);
                var exit = read.Exit;
                if (exit == null || exit.IsComplete || !IsPartOf(stranded, exit) || string.IsNullOrEmpty(exit.BaseBurner)) continue;
                if (!read.Parts.Any(p => p.Ref != stranded.Ref && (p.State is VaultWithdrawalState.Settled or VaultWithdrawalState.Pinned || RefundedByRule(p)))
                    && !BurnConsumedFromRule(stranded.ExitBurnHash ?? exit.BaseBurnTxHash, vfxHeight)) continue;
                if (AwaitsItsOwnPayment(stranded, read.Parts, vfxHeight)) continue;
                read.TryOnceMore(stranded); // its vault's free coins, once more
                var part = read.Parts.FirstOrDefault(p => p.Ref == stranded.Ref);
                if (part == null || part.State != VaultWithdrawalState.Waiting) continue;
                if (HeldBackUntried(part, vfxHeight)) continue; // not tried now, so not known to be unpayable: at the next look
                if (part.MatchMark is { Pass: > 0 }) continue; // its large vault's pass has not matched it to every kept payment yet

                var why = part.ReopenedAtBitcoinHeight > 0
                    ? $"its vault could not pay it {BtcAttestRules.ExitPartRefundBlocks} Bitcoin blocks after the spend that voided its transaction was buried; refunded to {exit.BaseBurner}"
                    : $"its vault could not pay it within {NeverFixedPartWaits(read.Parts, vfxHeight)} blocks while the rest of its exit was paid ({part.WaitingReason}); refunded to {exit.BaseBurner}";
                RefundPartByRule(part, exit, why, vfxHeight, db, read);
            }
        }

        /// <summary>What the budget has counted, less what it counts once a block whoever asks (<see cref="CoinWaits"/>): another try of the same counts the difference again.</summary>
        private static long CountedByEveryTry => _pinBudget is { } budget ? budget.Used - budget.UsedOnceABlock : 0;

        /// <summary>Tests only: the exit is read and tried again for each of its parts, as before it was read once for all of them.</summary>
        internal static bool ReadExitForEachPartForTests;

        /// <summary>
        /// What refunding the unpaid parts of one exit (<see cref="RefundUnpaidExitParts"/>) reads of it, read once for all of
        /// them: its record, its parts, the vault of each lock it drew on, and what trying it found. Read again for each part,
        /// an exit on many vaults cost every node its parts, its locks and its vaults' scripts as often as it has parts, all in one block.
        ///
        /// <para>Everything here is what reading and trying it again would give. The pass writes one part at a time: its row, the
        /// locks of its own vault and its refund. <see cref="Parts"/> holds that row itself, a lock's vault never changes, and
        /// what a try reads of the exit's other parts is of their own vaults (an exit has one part on a vault). So a try that
        /// fixed and settled nothing finds the same at the exit's next part, and is not made again, but counts for the block's
        /// budget as if it were: whether a node makes it again is its own affair. Any other write to the store, by a try or by
        /// anything else, and the exit is read and tried again (<see cref="StillHolds"/>).</para>
        /// </summary>
        private sealed class UnpaidExit
        {
            private readonly VaultWithdrawalRow _of;
            private readonly long _height;
            private readonly LiteDatabase? _db;
            private readonly Dictionary<string, bool> _neverPayable = new(StringComparer.Ordinal);
            private ILookup<string?, PoolUnlockAllocation>? _drawn;
            private long _version = BtcAttestStore.WritesVersion;                 // the store's when what is kept was last what it holds
            private (bool HeldBack, Dictionary<string, long> Counted)? _lastTry;  // what it counted for each part it tried

            public UnpaidExit(VaultWithdrawalRow anyPart, long vfxHeight, LiteDatabase? db)
            {
                (_of, _height, _db) = (anyPart, vfxHeight, db);
                Exit = VBTCBridgeBtcExitState.GetByBurnHash(anyPart.ExitBurnHash ?? "");
                Parts = ReadParts();
            }

            public VBTCBridgeBtcExitState? Exit { get; }

            /// <summary>The exit's parts as the store holds them.</summary>
            public List<VaultWithdrawalRow> Parts { get; private set; }

            /// <summary>What the exit drew on each vault (<see cref="DrawnOnVaults"/>).</summary>
            public ILookup<string?, PoolUnlockAllocation> Drawn => _drawn ??= DrawnOnVaults(Exit, _height);

            private List<VaultWithdrawalRow> ReadParts() => BtcAttestStore.ExitParts(_of.RequestHash, _of.RequestVfxHeight, _db);

            /// <summary>Whether <paramref name="part"/> is of this exit, and the store holds what was read of it.</summary>
            public bool StillHolds(VaultWithdrawalRow part) =>
                part.RequestHash == _of.RequestHash && part.RequestVfxHeight == _of.RequestVfxHeight && part.ExitBurnHash == _of.ExitBurnHash
                && BtcAttestStore.WritesVersion == _version;

            /// <summary>The pass closed one of <see cref="Parts"/>. After a try that wrote something, all is read again all the same.</summary>
            public void PartClosed()
            {
                if (_lastTry != null) _version = BtcAttestStore.WritesVersion;
            }

            /// <summary><see cref="ClosedAsNeverPayable"/>, its vault's scripts read once: a closed part stays as it is.</summary>
            public bool NeverPayable(VaultWithdrawalRow part)
            {
                if (part.State != VaultWithdrawalState.Void) return false;
                if (!_neverPayable.TryGetValue(part.Ref, out var never)) _neverPayable[part.Ref] = never = ClosedAsNeverPayable(part, _height, _db);
                return never;
            }

            /// <summary>
            /// <see cref="TryPinExitCounted"/> for the exit, unless its last try changed nothing: another would do the same. It is
            /// made again when the budget was spent since, as it then writes that the parts were held back.
            /// </summary>
            public void TryOnceMore(VaultWithdrawalRow part)
            {
                var heldBack = _height >= Globals.CoinsInValueOrderHeight && PinBudgetSpent(_height, _db);
                if (_lastTry is { } last && last.HeldBack == heldBack)
                {
                    if (_pinBudget != null) _pinBudget.Used += Parts.Where(p => p.State == VaultWithdrawalState.Waiting).Sum(p => last.Counted.GetValueOrDefault(p.Ref));
                    return;
                }
                var before = BtcAttestStore.WritesVersion;
                var tried = new List<(string Ref, long UsedBefore)>();
                TryPinExitCounted(part, _height, _db, tried);
                var used = CountedByEveryTry;
                _lastTry = null;
                if (BtcAttestStore.WritesVersion == before)
                    _lastTry = (heldBack, tried.Select((t, i) => (t.Ref, Counted: (i + 1 < tried.Count ? tried[i + 1].UsedBefore : used) - t.UsedBefore))
                        .ToDictionary(t => t.Ref, t => t.Counted, StringComparer.Ordinal));
                Parts = ReadParts(); // with why each waits now
            }
        }

        /// <summary>
        /// An exit part its vault does not pay, closed by rule and refunded to the exit's burner (its share of the burn, as a refund
        /// record the validators sign): void, its locks' share given back, and the exit complete once nothing of it is open.
        /// </summary>
        private static void RefundPartByRule(VaultWithdrawalRow part, VBTCBridgeBtcExitState exit, string why, long vfxHeight, LiteDatabase? db, UnpaidExit? read = null)
        {
            OnClosingForTests?.Invoke(part, db);
            part.State = VaultWithdrawalState.Void;
            part.ClosedAtVfxHeight = vfxHeight;
            part.ExitRefundedAtVfxHeight = vfxHeight;
            part.WaitingReason = why;
            BtcAttestStore.SaveWithdrawal(part, db);
            var drawn = read?.Drawn ?? DrawnOnVaults(exit, vfxHeight);
            GiveBackVoided(LessSharesGivenBack(drawn[part.SmartContractUID], new[] { part }), vfxHeight, why, exit, new[] { part }, drawn);
            RecordPartRefund(exit, part, vfxHeight);
            read?.PartClosed();

            var parts = read?.Parts ?? BtcAttestStore.ExitParts(part.RequestHash, part.RequestVfxHeight, db);
            if (parts.All(p => p.State == VaultWithdrawalState.Settled || RefundedByRule(p) ||
                (read?.NeverPayable(p) ?? ClosedAsNeverPayable(p, vfxHeight, db))))
            {
                exit.IsComplete = true;
                exit.BtcTxHash = string.Join(",", parts.Where(p => p.State == VaultWithdrawalState.Settled).OrderBy(p => p.Ref, StringComparer.Ordinal).Select(p => p.SettledTxid));
                VBTCBridgeBtcExitState.Update(exit);
            }
            SCLogUtility.Log($"Bridge exit for burn {exit.BaseBurnTxHash}: the part on vault {part.SmartContractUID} ({part.AmountSats} sats) is closed by rule at block {vfxHeight}: {why}.",
                "BtcWithdrawals.RefundPartByRule()");
        }

        /// <summary>
        /// The chain's refund of what one part still owes to the exit's burner, under "{burn}#{vault}": the record the
        /// validators sign for the vBTCb contract's refundBurn. Its satoshis less a share already refunded with its locks
        /// (<see cref="OwedSats"/>); nothing is recorded when that leaves nothing.
        /// </summary>
        private static void RecordPartRefund(VBTCBridgeBtcExitState exit, VaultWithdrawalRow part, long vfxHeight)
        {
            var owed = OwedSats(part) - part.OwnVaultFeeSats;
            if (owed <= 0) return;
            VBTCBridgeRefundState.TryInsert(new VBTCBridgeRefundState
            {
                RefundId = VBTCBridgeRefundState.PartRefundId(exit.BaseBurnTxHash, part.SmartContractUID),
                BaseBurnTxHash = exit.BaseBurnTxHash,
                BaseBurner = exit.BaseBurner!,
                AmountSats = owed,
                Reason = VBTCBridgeRefundState.ExitPartUnpaidReason,
                VfxTxHash = exit.ExitTxHash,
                VfxHeight = vfxHeight,
            });
        }

        /// <summary>
        /// A waiting exit part that never had a transaction (none fixed, no payment claimed, never reopened) and was requested
        /// more than <see cref="VBTCWithdrawalRequest.EXPIRY_BLOCKS"/> blocks ago: past the window in which an exit not paying
        /// would have been failed by rule (OnBlockStart).
        /// </summary>
        private static bool NeverPinnedPastItsWindow(VaultWithdrawalRow part, long vfxHeight) =>
            part.ReopenedAtBitcoinHeight == 0 && part.Pins.Count == 0 && part.RequestVfxHeight < vfxHeight - VBTCWithdrawalRequest.EXPIRY_BLOCKS;

        /// <summary>
        /// For the node's own views only (never consensus): when the wait of an exit's waiting part ends if nothing fixes or pays it. While nothing of the exit is paid it
        /// is failed as a whole (<see cref="ExpireExit"/>); a part of one that is paying is refunded to the burner (<see cref="RefundUnpaidExitParts"/>), at the
        /// first look past its wait, and from Globals.SignedExitPaymentSettlesHeight that is longer for one that <c>AwaitsItsOwn</c> payment
        /// (<see cref="NeverFixedPartWaits"/>). A block of Bitcoin's where a transaction of it was voided, and neither where nobody can be refunded.
        /// </summary>
        internal static (bool Paying, long? AtVfxHeight, long? AtBitcoinHeight, bool AwaitsItsOwn) EndOfWait(VaultWithdrawalRow part, IReadOnlyCollection<VaultWithdrawalRow>? exitParts = null)
        {
            var next = (Globals.LastBlock?.Height ?? 0) + 1;
            var parts = exitParts ?? BtcAttestStore.ExitParts(part.RequestHash, part.RequestVfxHeight);
            if (!parts.Any(p => p.Ref != part.Ref && (p.State is VaultWithdrawalState.Settled or VaultWithdrawalState.Pinned || RefundedByRule(p))) && !BurnConsumedFromRule(part.ExitBurnHash, next))
                return parts.Select(p => p.ReopenedAtBitcoinHeight).DefaultIfEmpty().Max() is > 0 and var voided
                    ? (false, null, voided + BtcAttestRules.ExitReopenBurialBlocks, false) : (false, ExpiresAtVfxHeight(part), null, false);

            long FirstLook(long wait) => (Math.Max(part.RequestVfxHeight + wait + 1, next) + BtcAttestRules.TakeRetryBlocks - 1) / BtcAttestRules.TakeRetryBlocks * BtcAttestRules.TakeRetryBlocks;
            var at = FirstLook(VBTCWithdrawalRequest.EXPIRY_BLOCKS);
            if (string.IsNullOrEmpty(VBTCBridgeBtcExitState.GetByBurnHash(part.ExitBurnHash ?? "")?.BaseBurner)
                || at < (part.ReopenedAtBitcoinHeight > 0 ? Globals.ExitPartRefundHeight : Globals.ExitPartUnpaidRefundHeight)) return (true, null, null, false);
            if (part.ReopenedAtBitcoinHeight > 0) return (true, null, part.ReopenedAtBitcoinHeight + BtcAttestRules.ExitReopenBurialBlocks + BtcAttestRules.ExitPartRefundBlocks, false);
            var wait = NeverFixedPartWaits(parts, at);
            return wait > VBTCWithdrawalRequest.EXPIRY_BLOCKS ? (true, FirstLook(wait), null, true) : (true, at, null, false);
        }

        /// <summary>A part reopened after its transactions were voided, whose voiding spend is not yet buried.</summary>
        private static bool VoidingSpendNotBuried(VaultWithdrawalRow part, LiteDatabase? db) =>
            part.ReopenedAtBitcoinHeight > 0
            && (BtcAttestStore.GetMeta(db)?.EventsThroughHeight ?? 0) < part.ReopenedAtBitcoinHeight + BtcAttestRules.ExitReopenBurialBlocks;

        /// <summary>
        /// Bitcoin shows one vault's part of an exit: the amount is added back to that vault's owner and the burn is
        /// used up for good; the exit is complete when every part is paid.
        /// </summary>
        private static void SettleExitPart(VaultWithdrawalRow row, string txid, Transaction report, long vfxHeight, LiteDatabase? db)
        {
            // Less a share already paid back (PayBackShares took it off this figure): settled again after a Bitcoin
            // reorganisation deeper than the share's wait, the part counts for what it paid and no more.
            BtcAttestStore.AddSettledExit(row.SmartContractUID, row.AmountSats - (row.ShareReturnedAtVfxHeight > 0 ? row.ShareReturnSats : 0), db);
            // Bitcoin has left a vault for this burn: it can never back another exit or unlock, whatever happens to the rest.
            VBTCBridgeConsumedBurn.TryMarkConsumed(row.ExitBurnHash, "BTC_EXIT_COMPLETE", report?.Hash ?? "", vfxHeight);

            var exit = VBTCBridgeBtcExitState.GetByBurnHash(row.ExitBurnHash ?? "");
            var parts = BtcAttestStore.ExitParts(row.RequestHash, row.RequestVfxHeight, db).OrderBy(p => p.Ref, StringComparer.Ordinal).ToList();
            // The exit is paying: its holder's cancel, if taken, is spent on every part (the parts not paid are closed by rule at its
            // turn, or fixed). Kept, a rewind that drops this payment would leave the exit cancelled with its burn consumed.
            foreach (var part in parts.Where(p => p.CancelRequestedAtVfxHeight != null && p.Ref != row.Ref))
            {
                part.CancelRequestedAtVfxHeight = null;
                BtcAttestStore.SaveWithdrawal(part, db);
            }
            if (exit == null || exit.IsComplete || !IsPartOf(row, exit)) return;
            if (parts.Any(p => p.State != VaultWithdrawalState.Settled && !ClosedAsNeverPayable(p, vfxHeight, db) && !RefundedByRule(p))) return;

            exit.IsComplete = true;
            exit.BtcTxHash = string.Join(",", parts.Where(p => p.State == VaultWithdrawalState.Settled).Select(p => p.SettledTxid));
            VBTCBridgeBtcExitState.Update(exit);
            SCLogUtility.Log($"Bridge exit for burn {exit.BaseBurnTxHash} completed by Bitcoin ({parts.Count} vault(s): {exit.BtcTxHash}; last reported in {report?.Hash}).", "BtcWithdrawals.SettleExitPart()");
        }

        /// <summary>
        /// One vault's part of an exit can never be paid: a coin pinned to it was spent by another transaction, or it
        /// rested on a coin that can never exist (a Bitcoin reorganisation). When another part of the exit is paid or
        /// pinned, the exit is paying in full and its burn may already be used, so the part is fixed again on its own
        /// vault's free coins (<see cref="TryPinExit"/>, this same report or when the vault next has coins), its locks
        /// still drawn: left voided, the burner's vBTC was burned on Base and that part never paid, retried or failed.
        /// Otherwise the part's locks are restored and taken out of use and the exit is marked failed, so that it can be
        /// made again from other locks; a part fixed again earlier is given up with it.
        /// </summary>
        /// <summary>Blocks a vault stays out of exit plans after an exit part on it is voided: about a day at 12 s a block.</summary>
        public const long VoidPauseBlocks = 7_200;

        /// <summary>
        /// Whether an exit part on this vault was voided within the last <see cref="VoidPauseBlocks"/> blocks before
        /// <paramref name="height"/>. Read from the chain's withdrawal rows, so the pause survives a restart, a rebuild and a
        /// snapshot restore, and every caster pauses the same vaults.
        /// </summary>
        public static bool PausedByVoidedExit(string scUID, long height, LiteDatabase? db = null) =>
            BtcAttestStore.WithdrawalsOf(scUID, VaultWithdrawalState.Void, db)
                .Any(r => r.IsBridgeExit && r.ClosedAtVfxHeight > 0 && height - r.ClosedAtVfxHeight < VoidPauseBlocks);

        /// <summary>
        /// A voided part's locks: from Globals.BridgeVoidKeepsLocksHeight given back for use in one pass (the void proves
        /// the exit unpaid), its vault kept out of exit plans for a while (<see cref="PausedByVoidedExit"/>); before it,
        /// blacklisted as older builds did.
        /// </summary>
        private static void GiveBackVoided(IReadOnlyList<PoolUnlockAllocation> allocations, long vfxHeight, string why, VBTCBridgeBtcExitState exit, IEnumerable<VaultWithdrawalRow> parts,
            ILookup<string?, PoolUnlockAllocation> drawn)
        {
            if (vfxHeight >= Globals.BridgeVoidKeepsLocksHeight)
            {
                VBTCBridgeLockState.RestoreUnlocks(GiveBacksOf(allocations), vfxHeight, outstandingByVault: OutstandingOnVaults(exit, parts, vfxHeight, drawn));
                return;
            }
            foreach (var allocation in allocations)
                VBTCBridgeLockState.BlacklistLock(allocation.LockId, allocation.UnlockAmount, SatsOf(allocation.UnlockAmount), $"exit voided: {why}");
        }

        /// <summary>
        /// What an exit gives back (<see cref="GivenBackAllocationsOf"/>), by the vault each lock belongs to: each lock looked up
        /// once, not again for every vault.
        /// </summary>
        private static ILookup<string?, PoolUnlockAllocation> DrawnOnVaults(VBTCBridgeBtcExitState? exit, long vfxHeight) =>
            GivenBackAllocationsOf(exit, vfxHeight).ToLookup(VaultOfLock, StringComparer.Ordinal);

        /// <summary>
        /// What an exit still has drawn on each vault of <paramref name="parts"/>: what it drew there, less a share of the part
        /// already given back on its locks (<see cref="ShareGivenBackSats"/>). A share paid back before
        /// Globals.ExitShareGivenBackHeight left no record on its locks; what it gave back is read from its refund to the
        /// burner, else taken as the whole share. Read only from Globals.BridgeGiveBackMinimumHeight
        /// (VBTCBridgeLockState.RestoreUnlocks), to hold a give-back to it. <paramref name="drawn"/>: what it drew on each vault
        /// (<see cref="DrawnOnVaults"/>), by a caller that has read it.
        /// </summary>
        internal static Dictionary<string, long> OutstandingOnVaults(VBTCBridgeBtcExitState exit, IEnumerable<VaultWithdrawalRow> parts, long vfxHeight,
            ILookup<string?, PoolUnlockAllocation>? drawn = null)
        {
            var outstanding = new Dictionary<string, long>(StringComparer.Ordinal);
            if (vfxHeight < Globals.BridgeGiveBackMinimumHeight) return outstanding;
            drawn ??= DrawnOnVaults(exit, vfxHeight);
            foreach (var part in parts.Where(p => p != null))
            {
                var onVault = drawn[part.SmartContractUID].Sum(a => SatsOf(a.UnlockAmount));
                var givenBack = part.ShareGivenBackOnLocks is { Count: > 0 } ? ShareGivenBackSats(part)
                    : part.ShareReturnedAtVfxHeight > 0 ? VBTCBridgeRefundState.Get(ShareRefundId(exit.BaseBurnTxHash, part.SmartContractUID))?.AmountSats ?? part.ShareReturnSats
                    : 0;
                outstanding[part.SmartContractUID] = onVault - givenBack;
            }
            return outstanding;
        }

        /// <summary>Allocations as one pass of give-backs, in their order.</summary>
        private static List<(string LockId, decimal Amount, long Sats)> GiveBacksOf(IEnumerable<PoolUnlockAllocation> allocations) =>
            allocations.Select(a => (a.LockId, a.UnlockAmount, SatsOf(a.UnlockAmount))).ToList();

        /// <summary>
        /// A part closed void that can never be paid: its destination is a script of its own vault (<see cref="PaysOwnVault"/>,
        /// from <see cref="Globals.WithdrawalOwnScriptAttributionHeight"/>). Its exit counts it as done; from
        /// <see cref="Globals.ExitPartUnpaidRefundHeight"/>, closed while another part of its exit is paying, it is refunded to the burner.
        /// </summary>
        private static bool ClosedAsNeverPayable(VaultWithdrawalRow part, long vfxHeight, LiteDatabase? db) =>
            part.State == VaultWithdrawalState.Void && PaysOwnVault(part, part.DestinationScriptHex, vfxHeight, db);

        private static void VoidExitPart(VaultWithdrawalRow row, long vfxHeight, LiteDatabase? db, string why)
        {
            var exit = VBTCBridgeBtcExitState.GetByBurnHash(row.ExitBurnHash ?? "");
            if (exit == null || !IsPartOf(row, exit)) return;
            var parts = BtcAttestStore.ExitParts(row.RequestHash, row.RequestVfxHeight, db);
            _closingWork += parts.Count;
            var others = parts.Where(p => p.Ref != row.Ref).ToList();
            // A part whose destination is an address of its own vault can never be paid (it is not fixed again, and its
            // transaction would only pay the vault): from WithdrawalOwnScriptAttributionHeight it is not reopened. It stays
            // void, its locks come back, and the exit completes once its other parts are paid (from ExitPartUnpaidRefundHeight,
            // refunded to the burner when another part is paying).
            var neverPayable = ClosedAsNeverPayable(row, vfxHeight, db);
            // From ExitPartTakeoverHeight a part that had a transaction is reopened even when nothing else of its exit is
            // paying: its exit fails (ExpireExit) only once the voiding spend is buried, so that its signed transaction
            // cannot confirm after the exit was made again elsewhere. A rewind before then brings that transaction back.
            var othersPaying = others.Any(p => p.State is VaultWithdrawalState.Settled or VaultWithdrawalState.Pinned || RefundedByRule(p))
                || BurnConsumedFromRule(row.ExitBurnHash, vfxHeight); // paid for once: reopened, so it is paid or refunded by rule, never left void unpaid
            if (row.State == VaultWithdrawalState.Void && !exit.IsComplete && !neverPayable
                && (othersPaying || (vfxHeight >= Globals.ExitPartTakeoverHeight && row.Pins.Count > 0)))
            {
                row.State = VaultWithdrawalState.Waiting;
                row.ClosedAtVfxHeight = 0;
                // The voiding report's block (the meta is saved before the coins change). A part of a report split in several
                // moves only the pending block: the events-through height still names an earlier block, and the wait counted
                // from it ended up to a whole wait early. From ExitReopenFromVoidingBlockHeight the pending block is read.
                var meta = BtcAttestStore.GetMeta(db);
                row.ReopenedAtBitcoinHeight = meta == null ? 0
                    : vfxHeight >= Globals.ExitReopenFromVoidingBlockHeight && meta.PendingNextPart != 0 ? meta.PendingPartBlockHeight
                    : meta.EventsThroughHeight;
                row.WaitingReason = othersPaying
                    ? $"its transaction was voided ({why}); fixed again on the vault's free coins once that spend is buried"
                    : $"its transaction was voided ({why}); once that spend is buried it is fixed again on the vault's free coins, or its exit fails and its locks come back";
                BtcAttestStore.SaveWithdrawal(row, db);
                ErrorLogUtility.LogError($"Bridge exit for burn {exit.BaseBurnTxHash}: the part on vault {row.SmartContractUID} was voided ({why}). " +
                    (othersPaying ? "Other parts are paid or pinned, so it is fixed again on its vault's free coins." : "It waits for the voiding spend to be buried before it is fixed again or its exit fails."),
                    "BtcWithdrawals.VoidExitPart()");
                return;
            }

            // A part that paid its own vault cost the vault that transaction's fee: from Globals.VaultFeesBookedHeight it is taken off
            // the locks the part gives back (and off its burner's refund, RecordPartRefund) and booked as paid out for the
            // exit, so neither the vault's owner nor its holders bear it.
            // Only where what the part still owes is refunded to its burner (from ExitPartUnpaidRefundHeight, with the burner
            // known): the part counts as paid less that refund, and its exit is not failed (a failed burn is exited again in
            // full, from locks that would then be short by the fee). Otherwise its locks come back in full, as before.
            var feeBooked = neverPayable && row.OwnVaultFeeSats > 0 && vfxHeight >= Globals.ExitPartUnpaidRefundHeight
                && !string.IsNullOrEmpty(exit.BaseBurner) && !exit.IsComplete;
            if (neverPayable && row.OwnVaultFeeSats > 0 && !feeBooked)
            {
                row.OwnVaultFeeSats = 0;
                BtcAttestStore.SaveWithdrawal(row, db);
            }
            var feeLeft = feeBooked ? row.OwnVaultFeeSats : 0;
            var givenBack = new List<PoolUnlockAllocation>();
            var drawn = DrawnOnVaults(exit, vfxHeight); // also for the parts closed with it below
            _closingWork += drawn.Sum(onVault => onVault.Count());
            foreach (var allocation in LessSharesGivenBack(drawn[row.SmartContractUID], new[] { row }))
            {
                var given = allocation;
                if (feeLeft > 0)
                {
                    var take = Math.Min(feeLeft, SatsOf(allocation.UnlockAmount));
                    feeLeft -= take;
                    BtcAttestStore.AddSettledExit(row.SmartContractUID, take, db);
                    given = new PoolUnlockAllocation { LockId = allocation.LockId, SmartContractUID = allocation.SmartContractUID, UnlockAmount = allocation.UnlockAmount - take / 100_000_000M };
                    if (given.UnlockAmount <= 0) continue;
                }
                givenBack.Add(given);
            }
            GiveBackVoided(givenBack, vfxHeight, why, exit, new[] { row }, drawn);
            _closingWork += PinCoinWriteCharge * givenBack.Count;
            var anyOpen = parts.Any(p => p.State == VaultWithdrawalState.Pinned);
            var anyPaid = parts.Any(p => p.State == VaultWithdrawalState.Settled || RefundedByRule(p)) || BurnConsumedFromRule(row.ExitBurnHash, vfxHeight);
            // From Globals.BridgeBurnOutcomeHeight a part that pays its own vault is refunded, and its exit kept paying, also with
            // no fee booked while another part still holds a signed transaction waiting on its voiding spend's burial: failed
            // here, the burn was exitable again in full while that part's transaction could still be paid after a deep reorg.
            var refundsInstead = feeBooked
                || vfxHeight >= Globals.BridgeBurnOutcomeHeight && neverPayable && vfxHeight >= Globals.ExitPartUnpaidRefundHeight
                   && !string.IsNullOrEmpty(exit.BaseBurner) && !exit.IsComplete
                   && others.Any(p => p.State == VaultWithdrawalState.Waiting && p.Pins.Count > 0);
            if (!anyOpen && !anyPaid && !exit.IsComplete && !refundsInstead)
            {
                // A part fixed again earlier (waiting, with dead pins) goes with the exit: it is made again from other locks.
                foreach (var refixed in others.Where(p => p.State == VaultWithdrawalState.Waiting && p.Pins.Count > 0))
                {
                    OnClosingForTests?.Invoke(refixed, db);
                    refixed.State = VaultWithdrawalState.Void;
                    refixed.ClosedAtVfxHeight = vfxHeight;
                    refixed.WaitingReason = $"the exit failed: {why}";
                    BtcAttestStore.SaveWithdrawal(refixed, db);
                    GiveBackVoided(LessSharesGivenBack(drawn[refixed.SmartContractUID], new[] { refixed }), vfxHeight, why, exit, new[] { refixed }, drawn);
                }
                exit.IsComplete = true;
                exit.BtcTxHash = $"{VBTCBridgeBtcExitState.FailedMarkerPrefix}void@{vfxHeight}";
                VBTCBridgeBtcExitState.Update(exit);
            }
            else if (neverPayable && !exit.IsComplete)
            {
                // From ExitPartUnpaidRefundHeight the part is refunded to the burner: its vBTC.b was burned on Base and nothing
                // left its vault for it. Below it the exit completed on its other parts and that share was nobody's.
                if (vfxHeight >= Globals.ExitPartUnpaidRefundHeight && !string.IsNullOrEmpty(exit.BaseBurner) && !RefundedByRule(row))
                {
                    row.ExitRefundedAtVfxHeight = vfxHeight;
                    row.WaitingReason = $"{why}; refunded to {exit.BaseBurner}";
                    BtcAttestStore.SaveWithdrawal(row, db);
                    RecordPartRefund(exit, row, vfxHeight);
                }
                if (parts.All(p => p.State == VaultWithdrawalState.Settled || ClosedAsNeverPayable(p, vfxHeight, db) || RefundedByRule(p)))
                {
                    // Every other part is paid already: the exit is complete, paid in the parts that could be paid.
                    exit.IsComplete = true;
                    exit.BtcTxHash = string.Join(",", parts.Where(p => p.State == VaultWithdrawalState.Settled).OrderBy(p => p.Ref, StringComparer.Ordinal).Select(p => p.SettledTxid));
                    VBTCBridgeBtcExitState.Update(exit);
                }
            }
            ErrorLogUtility.LogError($"Bridge exit for burn {exit.BaseBurnTxHash}: the part on vault {row.SmartContractUID} was voided ({why}). Its locks were restored" + (vfxHeight < Globals.BridgeVoidKeepsLocksHeight ? " and taken out of use." : "; its vault is left out of exit plans for a day.")
                + (anyOpen || anyPaid ? " Other parts of this exit are paid or will be." : " The exit was marked failed and can be made again."),
                "BtcWithdrawals.VoidExitPart()");
        }
    }
}
