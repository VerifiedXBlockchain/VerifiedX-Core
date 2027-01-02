using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Models;

namespace VerifiedXCore.Bitcoin.Attestation
{
    /// <summary>
    /// What the wallet API says about a vault the chain watches: its Bitcoin as consensus holds it, and where each
    /// withdrawal or bridge exit stands. Read-only, from chain state, so every node gives the same answer for any
    /// vault. Nothing here is consensus.
    /// </summary>
    public static class BtcVaultView
    {
        /// <summary>
        /// Prefix of the message for a withdrawal that is waiting for its Bitcoin transaction to be fixed. With
        /// <see cref="VBTCService.AwaitingConfirmationMarker"/> (fixed, not yet confirmed) it tells a caller of the
        /// completion routes that the withdrawal is in the chain's hands and needs nothing from it.
        /// </summary>
        public const string WaitingForPinMarker = "[AWAITING-BTC-PIN]";

        /// <summary>The first words of the answer for a request this node has not seen mined yet.</summary>
        public const string NotMinedYetMarker = "[NOT-MINED-YET]";

        /// <summary>Whether a completion message says the request is not in a block this node has applied yet: ask again shortly.</summary>
        public static bool IsNotMinedYet(string? message) => message != null && message.StartsWith(NotMinedYetMarker, StringComparison.Ordinal);

        /// <summary>Whether a completion message says "the chain is paying this; nothing to do" (rather than a failure).</summary>
        public static bool IsInTheChainsHands(string? message) =>
            message != null && (message.StartsWith(WaitingForPinMarker, StringComparison.Ordinal)
                || message.StartsWith(VBTCService.AwaitingConfirmationMarker, StringComparison.Ordinal));

        internal static string Stored(string? scUID) =>
            string.IsNullOrEmpty(scUID) ? "" : SmartContractStateTrei.GetSmartContractState(scUID)?.SmartContractUID ?? scUID;

        private static decimal Btc(long sats) => sats / BtcAttestBalance.SatsPerBtc;

        // ── A vault ─────────────────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// How the attestation rules see a vBTC V2 vault: watched (its Bitcoin is in consensus), or created before the
        /// recording height (the earlier rules until the enforcement height, frozen from then on).
        /// </summary>
        public sealed class VaultKind
        {
            /// <summary>The chain records this vault's Bitcoin; balances and withdrawals follow the attested coins.</summary>
            public bool Attested { get; init; }
            /// <summary>Created before the recording height: not watched, and frozen from <see cref="FreezeHeight"/>.</summary>
            public bool Legacy { get; init; }
            /// <summary>The block from which a legacy vault is frozen; null while that height is not set.</summary>
            public long? FreezeHeight { get; init; }
            /// <summary>Null when only the vault's code tells, and it was not to be run.</summary>
            public bool? Frozen { get; init; }
            public string? Note { get; init; }
            /// <summary>
            /// <see cref="ValidatorSecured"/> or <see cref="SelfCustodial"/> (<see cref="CustodyModelOf"/>). Here, in the kind
            /// every vault route returns, so no route shows a vault without saying how its Bitcoin is held. Null when only the vault's code tells, and it was not to be run.
            /// </summary>
            public string? CustodyModel { get; init; } = ValidatorSecured;
        }

        /// <summary>
        /// What kind of vault it is. <paramref name="mayRunCode"/> is asked before a watched vault's code is run: on a no, what only the
        /// code tells is null.
        /// </summary>
        public static VaultKind KindOf(string? scUID, Func<bool>? mayRunCode = null)
        {
            var attested = BtcAttestBalance.IsAttestedVault(Stored(scUID));
            var legacy = !attested && BtcLegacyFreeze.IsLegacyVault(scUID);
            var set = Globals.BitcoinAttestationHeight > 0 && Globals.BitcoinAttestationHeight < long.MaxValue / 2;
            var next = (Globals.LastBlock?.Height ?? 0) + 1;
            var (freezeTold, custodyTold) = (true, true);
            if (mayRunCode != null && attested)
            {
                (freezeTold, custodyTold) = (!BtcLegacyFreeze.HasCodeToRead(Stored(scUID), next), VerifiedXCore.Bitcoin.Services.VBTCChainView.AnswerKept(scUID!));
                if (!(freezeTold && custodyTold) && mayRunCode()) (freezeTold, custodyTold) = (true, true);
            }
            var frozenForItsCode = attested && freezeTold && BtcLegacyFreeze.IsFrozenForItsCode(Stored(scUID), next);
            var frozen = legacy && BtcLegacyFreeze.Active(next) || frozenForItsCode;
            return new VaultKind
            {
                Attested = attested,
                Legacy = legacy,
                FreezeHeight = frozenForItsCode ? Globals.ContractTextReadCountHeight : legacy && set ? Globals.BitcoinAttestationHeight : null,
                Frozen = freezeTold ? frozen : null,
                CustodyModel = custodyTold ? CustodyModelOf(scUID) : null,
                Note = frozenForItsCode ? $"This vault's code does not read as the vault whose Bitcoin the chain watches. It has been frozen since block {Globals.ContractTextReadCountHeight}."
                    : !legacy ? null
                    : frozen ? $"This vault was created before Bitcoin attestation and has been frozen since block {Globals.BitcoinAttestationHeight}."
                    : set ? $"This vault was created before Bitcoin attestation. It is frozen from block {Globals.BitcoinAttestationHeight}: move everything to a new vault before then. Anything left stays there."
                    : "This vault was created before Bitcoin attestation. It will be frozen at the enforcement height once that is set: plan to move to a new vault.",
            };
        }

        /// <summary>The custody model of a public vault: a threshold of the validator seats signs for it.</summary>
        public const string ValidatorSecured = "validator-secured";
        /// <summary>The custody model of an S3C vault: only validators its owner runs sign for it.</summary>
        public const string SelfCustodial = "self-custodial";

        /// <summary>
        /// How a vault's Bitcoin is held, as the trust model of 3 December 2026 words it: a public vault is validator-secured
        /// (its coins are safe while no signing threshold of its key holders colludes), and only an S3C vault, signed for by
        /// validators its owner runs, is self-custodial.
        /// </summary>
        public static string CustodyModelOf(string? scUID) =>
            VerifiedXCore.Bitcoin.Services.VBTCChainView.GetVault(scUID)?.Feature?.IsS3C == true ? SelfCustodial : ValidatorSecured;

        /// <summary>A watched vault's Bitcoin: its script, its coins, its totals and its open withdrawals. Null when the vault is not watched.</summary>
        public static object? Vault(string? scUID)
        {
            scUID = Stored(scUID);
            var script = BtcAttestStore.ScriptRowForVault(scUID);
            if (script == null) return null;
            var total = BtcAttestStore.Total(scUID);
            var meta = BtcAttestStore.GetMeta();
            var coins = BtcAttestStore.CoinsOf(scUID);
            var open = WithdrawalsInShort.ForAList(scUID, _ => true);
            return new
            {
                SmartContractUID = scUID,
                Attested = true,
                CustodyModel = CustodyModelOf(scUID),
                script.DepositAddress,
                DepositScriptHex = script.ScriptHex,
                script.CreatedAtVfxHeight,
                script.WatchFromBitcoinHeight,
                BitcoinTipHeight = meta?.TipHeight ?? 0,
                EventsThroughBitcoinHeight = meta?.EventsThroughHeight ?? 0,
                ConfirmationsRequired = BtcAttestRules.Depth,
                HeldBtc = Btc(total.HeldSats),
                total.HeldSats,
                total.UnspentSats,
                total.PinnedSats,
                PaidOutForBridgeExitsSats = total.SettledExitSats,
                // Bitcoin fees of releases (a requester had its withdrawal's coins sent back to the vault); each came out of that requester's refund.
                ReleaseFeesSats = total.ReleaseFeeSats,
                // Bitcoin fees of moving the vault's coins to a new key (plan 8.8); they fall on the owner's figure.
                SweepFeesSats = total.SweepFeeSats,
                // Sweep fees not paid yet, kept back from what the owner can spend (from VaultAccountingV3Height at the most a sweep
                // can be fixed or raised to): the owner's figure is held at least this far above the holders' due.
                SweepFeesKeptBackSats = BtcWithdrawals.SweepFeesAhead(scUID, null, (Globals.LastBlock?.Height ?? 0) + 1),
                // What the vault holds less than it owes, which every payment it makes is cut by its part of (BtcWithdrawals.ShortfallShare);
                // 0 when it holds what it owes. Shown so a holder sees the cut before asking for a withdrawal.
                ShortfallSats = BtcWithdrawals.ShortfallSatsOf(scUID, (Globals.LastBlock?.Height ?? 0) + 1),
                // What the vault has paid back to requesters of settled withdrawals of the share of a shortfall they were not paid.
                ShareReturnSats = total.ShareReturnSats,
                // What settled payments recorded as owed and the vault has not paid back: paid first when it holds more than it owes.
                ShareOwedSats = total.ShareOwedSats,
                // The vault's keys, oldest first: DepositAddress above is the current one. An older address still counts
                // (what is sent there is credited and moved on) for as long as its key's holders sign.
                Keys = BtcAttestStore.ScriptRowsForVault(scUID).Select(k => new
                {
                    k.Generation, k.DepositAddress, KeyUID = BtcVaultKeys.KeyUidOf(k), Holders = BtcVaultKeys.Holders(k).Count,
                    MinSigners = BtcVaultKeys.MinSigners(k), HealthyHolders = k.HealthyHolders < 0 ? (int?)null : k.HealthyHolders,
                    k.HealthCheckedAtVfxHeight, RekeyDue = k.RekeyDueSinceVfxHeight > 0 && k.RetiredAtVfxHeight == 0,
                    k.RekeyDueSinceVfxHeight, Current = k.RetiredAtVfxHeight == 0, k.RetiredAtVfxHeight, k.CreatedAtVfxHeight,
                    FreeSats = BtcAttestStore.FreeCoinsOf(scUID).Where(c => BtcAttestStore.ScriptRowOfCoin(c)?.ScriptHex == k.ScriptHex).Sum(c => c.ValueSats),
                }).ToList(),
                CanSign = BtcVaultKeys.CannotSignRefusal(scUID) == null,
                Coins = coins.Where(c => c.Status != VaultCoinStatus.Spent && c.Status != VaultCoinStatus.Orphaned)
                    .OrderBy(c => c.CreatedInHeight).ThenBy(c => c.Outpoint, StringComparer.Ordinal)
                    .Select(c => new { c.Outpoint, c.ValueSats, Status = c.Status.ToString(), c.CreatedInHeight, c.IsCoinbase, HeldFor = c.PinnedToRef, AlsoHeldFor = c.AlsoPinnedTo }).ToList(),
                SpentCoinCount = coins.Count(c => c.Status == VaultCoinStatus.Spent),
                // Created by a Bitcoin block that a deep reorganisation removed: not counted, back if the transaction confirms again.
                OrphanedCoins = coins.Where(c => c.Status == VaultCoinStatus.Orphaned)
                    .OrderBy(c => c.Outpoint, StringComparer.Ordinal).Select(c => new { c.Outpoint, c.ValueSats, HeldFor = c.PinnedToRef }).ToList(),
                // The first of them with their transactions, one row read at a time; the others say how many they have.
                OpenWithdrawals = open.Select((w, i) => i < ListedWithTransactions && BtcAttestStore.Withdrawal(w.Row.Ref) is { } whole ? Describe(whole) : Describe(w.Row, w.Says)).ToList(),
            };
        }

        /// <summary>
        /// How many of a vault's open withdrawals, the oldest first, are listed with their transactions. Each has the whole text of
        /// every transaction fixed for it: listed for thousands, one answer took a gigabyte. The transactions of any one are in
        /// <see cref="Withdrawal"/>.
        /// </summary>
        public const int ListedWithTransactions = 100;

        // ── A withdrawal ────────────────────────────────────────────────────────────────────────────────────

        /// <summary>One withdrawal's row for a watched vault, or null when there is none (the vault is not watched, or the request is unknown there).</summary>
        /// <summary>
        /// Whether a withdrawal on a watched vault can still be cancelled: only while no Bitcoin transaction is fixed for it, once
        /// (a held one's cancel is taken and closes it at its vault's turn: VaultWithdrawalRow.CancelRequestedAtVfxHeight).
        /// </summary>
        public static bool CanCancel(string? scUID, string? requestHash) =>
            Row(scUID, requestHash) is { } row && row.State == VaultWithdrawalState.Waiting && !row.IsBridgeExit && !row.IsSweep && row.CancelRequestedAtVfxHeight == null;

        /// <summary>The height a cancellation sent now is judged at: the next block's.</summary>
        private static long NextHeight => (Globals.LastBlock?.Height ?? 0) + 1;

        public static VaultWithdrawalRow? Row(string? scUID, string? requestHash) =>
            string.IsNullOrEmpty(requestHash) ? null : BtcAttestStore.Withdrawal(BtcWithdrawals.RefOf(requestHash, Stored(scUID)));

        /// <summary>Where a withdrawal from a watched vault stands, for the API. Null when there is no such withdrawal.</summary>
        public static object? Withdrawal(string? scUID, string? requestHash)
        {
            var row = Row(scUID, requestHash);
            return row == null ? null : Describe(row);
        }

        /// <summary>Every part of the bridge exit the chain holds for a burn, with the exit record. Null when no exit is recorded for it.</summary>
        public static object? Exit(string? baseBurnTxHash)
        {
            var exit = VBTCBridgeBtcExitState.GetByBurnHash(baseBurnTxHash ?? "");
            if (exit == null) return null;
            var watched = BtcWithdrawals.IsWatchedExit(exit);
            var parts = watched ? BtcAttestStore.ExitParts(exit.ExitTxHash, exit.ExitVfxHeight).OrderBy(p => p.Ref, StringComparer.Ordinal).ToList() : new List<VaultWithdrawalRow>();
            return new
            {
                exit.BaseBurnTxHash,
                exit.ExitTxHash,
                exit.ExitVfxHeight,
                exit.Amount,
                exit.AmountSats,
                exit.BtcDestination,
                PaidByPinnedTransactions = watched,
                Status = exit.IsFailedRecord ? "Failed" : exit.IsComplete ? "Complete" : parts.Any(p => p.State == VaultWithdrawalState.Pinned || p.State == VaultWithdrawalState.Settled) ? "Pinned" : "Waiting",
                exit.IsComplete,
                Failed = exit.IsFailedRecord,
                BitcoinTransactions = exit.IsComplete && !exit.IsFailedRecord ? exit.BtcTxHash : null,
                FailureRecord = exit.IsFailedRecord ? exit.BtcTxHash : null,
                Parts = parts.Select(p => Describe(p, FixedFigures.Of(p), parts)).ToList(),
            };
        }

        private static object Describe(VaultWithdrawalRow row) => Describe(row, FixedFigures.Of(row));

        /// <param name="row">Whole, or without its transactions (<see cref="WithdrawalsInShort"/>), which are then not listed.</param>
        /// <param name="says">What they say in short.</param>
        /// <param name="exitParts">All parts of the exit it is a part of, whole, if they are read already.</param>
        private static object Describe(VaultWithdrawalRow row, FixedFigures says, List<VaultWithdrawalRow>? exitParts = null)
        {
            var exitWait = row.State == VaultWithdrawalState.Waiting && row.IsBridgeExit ? BtcWithdrawals.EndOfWait(row, exitParts) : default;
            var held = row.State == VaultWithdrawalState.Held;
            var open = row.State == VaultWithdrawalState.Waiting || row.State == VaultWithdrawalState.Pinned || held;
            var pinned = row.State == VaultWithdrawalState.Pinned && !row.IsBridgeExit && !row.IsSweep;
            return new
            {
                row.SmartContractUID,
                RequestHash = row.RequestHash,
                Kind = row.IsBridgeExit ? "BridgeExit" : row.IsSweep ? "Sweep" : "Withdrawal",
                BaseBurnTxHash = row.ExitBurnHash,
                Requester = string.IsNullOrEmpty(row.Requester) ? null : row.Requester,
                State = row.State.ToString(),
                Summary = Summary(row, says, exitWait),
                Amount = Btc(row.AmountSats),
                row.AmountSats,
                FeeRate = says.Pays ?? row.FeeRate,
                row.RequestVfxHeight,
                // For a withdrawal: later than its 360 blocks while it waits for a withdrawal that pays less to stop moving. For an exit's part: when its
                // exit is failed or the part refunded (BtcWithdrawals.EndOfWait); null where that goes by Bitcoin's blocks, or does not come.
                ExpiresAtVfxHeight = row.State != VaultWithdrawalState.Waiting ? (long?)null
                    : row.IsBridgeExit ? exitWait.AtVfxHeight : BtcWithdrawals.ExpiresAtVfxHeight(row),
                WaitingFor = row.State == VaultWithdrawalState.Waiting || held ? row.WaitingReason : null,
                // For one whose coins another transaction took while a payment of its own may still confirm: refunded after this block unless a payment settles it.
                RefundedAfterVfxHeight = row.HeldUntilVfxHeight,
                ClosedBecause = open || row.State == VaultWithdrawalState.Settled ? null : row.WaitingReason,
                BitcoinTxid = held ? null : row.SettledTxid ?? says.NewestTxid,
                row.SettledTxid,
                ClosedAtVfxHeight = open ? (long?)null : row.ClosedAtVfxHeight,
                CanCancel = row.State == VaultWithdrawalState.Waiting && !row.IsBridgeExit && !row.IsSweep && row.CancelRequestedAtVfxHeight == null,
                // Held back by its block's budget: tried again at its vault's turn among the held rows.
                HeldBack = NextHeight >= Globals.WithdrawalMatchBudgetHeight && BtcWithdrawals.HeldSince(row) != null,
                // Its requester's cancel is taken: it is closed at its vault's turn, settled if Bitcoin shows a payment of it, else refunded.
                CancelTaken = row.State == VaultWithdrawalState.Waiting && row.CancelRequestedAtVfxHeight != null,
                CanRaiseFee = pinned && BtcWithdrawals.HasRoomForPayment(says) && !says.LiveRelease,
                // The requester may give a pinned withdrawal up: its coins are sent back to the vault, and it is refunded less that Bitcoin fee.
                CanRelease = pinned && BtcWithdrawals.HasRoomForRelease(says),
                Releasing = pinned && says.LiveRelease,
                // From this block on, another withdrawal of the vault that pays a higher fee rate may be fixed on this one's coins.
                CoinsCanBeTakenFromVfxHeight = pinned && says.Pays != null ? says.MovingSince + BtcAttestRules.StuckPinBlocks : (long?)null,
                // More than are listed when the list this stands in is a long one (ListedWithTransactions).
                TransactionCount = says.Transactions,
                Transactions = (row.Pins ?? new()).Select(p => new
                {
                    p.Txid,
                    Kind = p.IsRelease ? "Release" : "Payment",
                    FeeRate = p.FeeRate > 0 ? p.FeeRate : row.FeeRate,
                    p.FeeSats,
                    p.DestinationSats,
                    p.ChangeSats,
                    p.Inputs,
                    p.PinnedAtVfxHeight,
                    p.Superseded,
                    p.Dead,
                    Confirmed = row.SettledTxid == p.Txid,
                    UnsignedTxHex = p.TxHex,
                }).ToList(),
            };
        }

        /// <summary>What becomes of an exit's waiting part that its vault cannot pay (<see cref="BtcWithdrawals.EndOfWait"/>).</summary>
        private static string UnlessFixed((bool Paying, long? AtVfxHeight, long? AtBitcoinHeight, bool AwaitsItsOwn) wait) => wait switch
        {
            { Paying: false, AtVfxHeight: { } at } => $"If the exit cannot be fixed by block {at} it is failed, its locks are restored and it is made again.",
            { Paying: false } => $"A transaction of the exit was voided. If the exit cannot be fixed again by Bitcoin block {wait.AtBitcoinHeight} it is failed, its locks are restored and it is made again.",
            { AwaitsItsOwn: true } => $"The rest of the exit was paid by a payment signed before the chain was rewound, and this part's own may still confirm. If nothing pays it by block {wait.AtVfxHeight} it is refunded to the exit's burner on Base.",
            { AtVfxHeight: { } at } => $"The exit is being paid. If this part's vault cannot pay it by block {at} it is refunded to the exit's burner on Base.",
            { AtBitcoinHeight: { } at } => $"The exit is being paid, and a transaction of this part was voided. If its vault cannot pay it by Bitcoin block {at} it is refunded to the exit's burner on Base.",
            _ => "The exit is being paid, so it is not failed: this part waits until its vault can pay it.",
        };

        private static string Summary(VaultWithdrawalRow row, FixedFigures says, (bool Paying, long? AtVfxHeight, long? AtBitcoinHeight, bool AwaitsItsOwn) exitWait)
        {
            var what = row.IsBridgeExit ? "This part of the bridge exit" : row.IsSweep ? "This move of the vault's coins to its new key" : "This withdrawal";
            switch (row.State)
            {
                case VaultWithdrawalState.Waiting when !row.IsBridgeExit && row.CancelRequestedAtVfxHeight != null:
                    return $"{what} was cancelled by its requester while its block's budget held it back. It is closed at its vault's turn among the held withdrawals, a block or a few later: paid by the payment if Bitcoin already shows one for it, and then not refunded; otherwise its vBTC is returned in full. Nothing more is fixed for it.";
                case VaultWithdrawalState.Waiting:
                    return $"{what} is waiting for its Bitcoin transaction to be fixed ({row.WaitingReason ?? "the vault's coins"}). That happens by itself as soon as the vault's coins allow. "
                        + (row.IsBridgeExit
                            ? row.CancelRequestedAtVfxHeight != null
                                ? "Its holder has cancelled the exit while a part of it was held back: the exit is closed at its turn, each part matched first to the payments Bitcoin shows. With none paid the exit is cancelled and the burn refunded. A part paid is settled, and the exit is paying: the parts not paid are refunded part by part to the exit's burner on Base, or, with no burner recorded, fixed and paid as any exit's. A part Bitcoin pays before that turn spends the cancel too: the other parts are then fixed and paid as any exit's, and one its vault cannot pay is refunded by rule."
                                    + (BtcWithdrawals.ExitsSettleBySignedPayment(NextHeight) ? " So are they where the part paid was paid by a payment signed before the chain was rewound: theirs may confirm too." : "")
                                : UnlessFixed(exitWait)
                            : $"If it cannot be fixed by block {BtcWithdrawals.ExpiresAtVfxHeight(row)} it is closed and the vBTC returned. "
                              + (row.CancelRequestedAtVfxHeight != null
                                  ? "Its requester has cancelled it: it is closed at its vault's turn among the withdrawals its block's budget held back, paid if Bitcoin already shows a payment of it and refunded in full otherwise."
                                  : NextHeight >= Globals.WithdrawalMatchBudgetHeight && BtcWithdrawals.HeldSince(row) != null
                                  ? "Its block's budget held it back: it is tried again at its vault's turn. Until then its requester can cancel it; the cancel closes it at that turn."
                                  : "Until then its requester can cancel it."));
                case VaultWithdrawalState.Pinned when says.NewestIsRelease:
                    return $"{what} is being given up by its requester: Bitcoin transaction {says.NewestTxid} returns its coins to the vault. The vault's signers sign and broadcast it on their own. When Bitcoin has confirmed it {BtcAttestRules.Depth} times the withdrawal is closed and the vBTC returned, less that transaction's fee of {says.NewestFeeSats} sats. If one of its payments confirms first, it is paid instead.";
                case VaultWithdrawalState.Pinned:
                    return $"{what} is paid by Bitcoin transaction {says.NewestTxid}, fixed by the chain. The vault's signers sign and broadcast it on their own, and it completes when Bitcoin has confirmed it {BtcAttestRules.Depth} times. Nothing needs to be done."
                        + (row.IsBridgeExit ? "" : " If it is not confirming, its requester can raise the fee, or give the withdrawal up and have the vBTC back (a release).");
                case VaultWithdrawalState.Held:
                    return $"The coins this withdrawal was to be paid from were taken by Bitcoin transaction {row.HeldForTxid}. If the vault's signers confirm a payment they signed for this one, it is completed; if not, the vBTC is returned to its requester after block {row.HeldUntilVfxHeight}. Nothing needs to be done.";
                case VaultWithdrawalState.Settled:
                    return $"{what} was paid by Bitcoin transaction {row.SettledTxid}.";
                case VaultWithdrawalState.Released:
                    return $"{what} was given up by its requester: Bitcoin transaction {row.SettledTxid} returned its coins to the vault. The vBTC was returned to its requester, less that transaction's fee.";
                default:
                    return $"{what} was closed ({row.State}): {row.WaitingReason}. "
                        + (row.IsBridgeExit ? "Its bridge locks were restored." : "The vBTC was returned to its requester.");
            }
        }

        // ── The completion routes ───────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// What the "complete a withdrawal" calls return for a watched vault, in the shape they have always returned.
        /// Nobody completes such a withdrawal by hand: the answer says where it stands. Success is true once Bitcoin has
        /// paid it; while the chain is still paying it the message starts with one of the two markers
        /// (<see cref="IsInTheChainsHands"/>), which callers treat as "wait", not as a failure.
        /// </summary>
        public static (bool Success, string VfxTxHash, string BtcTxHash, string Message) Completion(string? scUID, string? requestHash)
        {
            var row = Row(scUID, requestHash);
            if (row == null)
                return (false, "", "", $"{NotMinedYetMarker} Withdrawal request {requestHash} is not recorded on vault {scUID}. If it was just sent, it has not been mined yet: ask again in a moment.");
            var says = FixedFigures.Of(row);
            var summary = Summary(row, says, row.State == VaultWithdrawalState.Waiting && row.IsBridgeExit ? BtcWithdrawals.EndOfWait(row) : default);
            switch (row.State)
            {
                case VaultWithdrawalState.Settled:
                {
                    var request = VBTCWithdrawalRequest.GetByTransactionHash(row.RequestHash, row.SmartContractUID);
                    return (true, request?.CompletionTxHash ?? "", row.SettledTxid ?? "", summary);
                }
                case VaultWithdrawalState.Pinned:
                    return (false, "", says.NewestTxid ?? "", $"{VBTCService.AwaitingConfirmationMarker} {summary}");
                case VaultWithdrawalState.Waiting:
                    return (false, "", "", $"{WaitingForPinMarker} {summary}");
                case VaultWithdrawalState.Held:
                    return (false, "", "", $"{VBTCService.AwaitingConfirmationMarker} {summary}");
                default:
                    return (false, "", "", summary);
            }
        }

        /// <summary>
        /// The JSON the completion routes answer with for a watched vault; null for any other vault (the route then
        /// does what it has always done).
        /// </summary>
        public static object? CompletionAnswer(string? scUID, string? requestHash)
        {
            if (!BtcAttestBalance.IsAttestedVault(Stored(scUID))) return null;
            var (success, vfxTxHash, btcTxHash, message) = Completion(scUID, requestHash);
            var row = Row(scUID, requestHash);
            var waiting = IsInTheChainsHands(message);
            return new
            {
                // "Success" as these routes have always meant it for a caller that polls them: the withdrawal is paid
                // or is being paid. False only when there is nothing to wait for. Whether it IS paid is "Paid": until
                // then its Bitcoin transaction can still be replaced by a fee raise, lose its coins to another
                // withdrawal, or be released, so the transaction is named apart from the one that paid.
                Success = success || waiting,
                Paid = row != null && row.State == VaultWithdrawalState.Settled,
                Attested = true,
                Message = message,
                Status = row == null ? "Unknown" : row.State switch
                {
                    VaultWithdrawalState.Settled => "Completed",
                    VaultWithdrawalState.Pinned or VaultWithdrawalState.Held => "Awaiting_BTC_Confirmation",
                    VaultWithdrawalState.Waiting => "Awaiting_BTC_Transaction",
                    _ => "Closed",
                },
                // Nothing for the caller to do once the request is in the chain's hands; before that (it is not mined
                // yet, or the hash is wrong) there is: ask again, or check the hash.
                NothingToDo = row != null,
                NotMinedYet = row == null,
                VFXTransactionHash = string.IsNullOrEmpty(vfxTxHash) ? null : vfxTxHash,
                BTCTransactionHash = row != null && row.State == VaultWithdrawalState.Settled && !string.IsNullOrEmpty(btcTxHash) ? btcTxHash : null,
                PinnedBTCTransactionHash = row != null && row.State == VaultWithdrawalState.Pinned && !string.IsNullOrEmpty(btcTxHash) ? btcTxHash : null,
                SmartContractUID = Stored(scUID),
                WithdrawalRequestHash = requestHash,
                Withdrawal = row == null ? null : Describe(row),
                // This node's own view, apart from the chain's answer above: whether the report it waits for is late.
                BitcoinReporting = BtcReportDelay.Withdrawal(scUID, requestHash),
            };
        }

        // ── The network ─────────────────────────────────────────────────────────────────────────────────────

        /// <summary>The attestation layer as this node's chain state holds it (the heights, the Bitcoin tip, the signer set).</summary>
        public static object Network()
        {
            static long? Set(long height) => height > 0 && height < long.MaxValue / 2 ? height : null;
            var tip = Globals.LastBlock?.Height ?? 0;
            var meta = BtcAttestStore.GetMeta();
            var epoch = BtcAttestRules.EpochOf(tip);
            var signers = meta == null ? null : BtcAttestStore.SignerSet(epoch);
            return new
            {
                Network = BtcAttestRules.NetworkTag,
                VfxHeight = tip,
                ObserveHeight = Set(Globals.BitcoinAttestationObserveHeight),
                RecordHeight = Set(Globals.BitcoinAttestationRecordHeight),
                EnforceHeight = Set(Globals.BitcoinAttestationHeight),
                Recording = BtcAttestRules.Recording(tip + 1),
                Enforced = BtcAttestRules.Enforced(tip + 1),
                Started = meta != null,
                BitcoinCheckpointHeight = meta?.CheckpointHeight,
                BitcoinTipHeight = meta?.TipHeight,
                BitcoinTipHash = meta?.TipHash,
                EventsThroughBitcoinHeight = meta?.EventsThroughHeight,
                ConfirmationsRequired = BtcAttestRules.Depth,
                SignerEpoch = epoch,
                Signers = signers?.Addresses.Count ?? 0,
                SignaturesRequired = signers == null ? 0 : BtcAttestRules.RequiredSignatures(signers.Addresses.Count),
                OpenWithdrawals = meta == null ? 0
                    : BtcAttestStore.CountInState(VaultWithdrawalState.Waiting) + BtcAttestStore.CountInState(VaultWithdrawalState.Pinned) + BtcAttestStore.CountInState(VaultWithdrawalState.Held),
            };
        }
    }
}
