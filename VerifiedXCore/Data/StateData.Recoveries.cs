using System.Text.RegularExpressions;
using LiteDB;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Models;
using VerifiedXCore.Models.SmartContracts;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Data
{
    /// <summary>
    /// A reserve's Recover() from Globals.BlockWriteLimitHeight. Its own block moves the VFX and the tokens; the rest (the reserve's
    /// waiting payments, contracts, token contracts and vault positions) moves from the next block's start on,
    /// BlockWriteLimit.RecoveryUnitsPerBlock a block for all recoveries together. Before it one such transaction made every node
    /// write all of it in one block, for as long as that took, and nothing bounds what a reserve holds. A Recover() itself is a few rows
    /// whatever the reserve holds, so however many wait, a block has room for hundreds and none waits long to freeze its reserve.
    ///
    /// The rest is gone through once, in an order that is the same on every node: the waiting payments by when they fall due, the
    /// others by the contract's UID and the position's id. Until its end the reserve is frozen: it sends nothing and is handed no
    /// contract (LedgerIntegrityRules.ReserveBeingRecovered), and none of the payments the recovery takes back goes out
    /// (<see cref="TakesBack"/>). So who holds the reserve's key gains nothing by what is not moved yet, and nobody can keep the
    /// recovery going by sending the reserve more: what else arrives behind the place it has come to stays for another Recover().
    /// </summary>
    public partial class StateData
    {
        /// <summary>How the hash of the row begins that hands a vault over later (<see cref="LockedForHandoverWhileYoung"/>); a transaction's is hex.</summary>
        internal const string HandoverHash = "recover-handover:";

        // ── The order a recovery goes by ─────────────────────────────────────────────────────────────────────────

        // Four indexes whose keys begin with the reserve. Only letters, digits and the separators, always at the same places: such
        // texts sort alike on every machine, which others do not (ChangeOrder). By the height a row last changed they would not do: a
        // row older than that field has 0 on some nodes and its height on others. Rows that are no reserve's have no key. Every contract's
        // UID has the form asked for here (LedgerIntegrityRules.ContractUids at every height; those made before that rule have it too).
        private const string IsReserve = "'^xRBX[0-9A-Za-z]{1,60}$'";
        private const string UidKey = "IIF(IS_MATCH($.SmartContractUID, '^[0-9a-f]{1,64}:[0-9]{1,20}$') = true, REPLACE($.SmartContractUID, ':', 'g'), '')";
        private static string ByUid(string whose) => $"IIF(IS_MATCH({whose}, {IsReserve}) = true, {whose} + '|' + {UidKey}, null)";

        internal const string WaitingIndexName = "ReserveWaiting", ContractsIndexName = "ReserveOwns", TokensIndexName = "ReserveOwnsToken", PositionsIndexName = "ReserveHolds";
        internal const string WaitingIndex = "IIF($.ReserveTransactionStatus = 'Pending' AND IS_MATCH($.Hash, '^" + HandoverHash + "') = false, $.FromAddress + '|' + FORMAT($.ConfirmTimestamp, 'D19') + '|' + $.Hash, null)";
        internal static readonly string ContractsIndex = ByUid("$.OwnerAddress"), TokensIndex = ByUid("$.TokenDetails.ContractOwner");
        internal const string PositionsIndex = "IIF($.Balance > 0 AND IS_MATCH($.Address, " + IsReserve + ") = true, $.Address + '|' + $._id, null)";

        internal static void EnsureRecoveryIndexes(LiteDatabase reserves, LiteDatabase contracts)
        {
            ReserveRecovery.EnsureIndexes(reserves);
            reserves.GetCollection<ReserveTransactions>(DbContext.RSRV_RESERVE_TRANSACTIONS).EnsureIndex(WaitingIndexName, WaitingIndex);
            var rows = contracts.GetCollection<SmartContractStateTrei>(DbContext.RSRV_SCSTATE_TREI);
            rows.EnsureIndex(ContractsIndexName, ContractsIndex);
            rows.EnsureIndex(TokensIndexName, TokensIndex);
            contracts.GetCollection<VaultLedgerEntry>(VaultLedgerStore.CollectionName).EnsureIndex(PositionsIndexName, PositionsIndex);
        }

        private static string WaitingPlace(string reserve, long due, string hash) => $"{reserve}|{ChangeOrder.Number(due)}|{hash}";
        private static string UidPlace(string? uid) => uid != null && Regex.IsMatch(uid, "^[0-9a-f]{1,64}:[0-9]{1,20}$") ? uid.Replace(':', 'g') : "";

        /// <summary>One thing a recovery moves: its place in the order, what moving it counts for, the move, and its row (null: another address's).</summary>
        private sealed record RecoveryPart(string Place, long Units, Func<Task> Move, object? Row);

        /// <summary>
        /// What comes after the place the recovery has come to, up to <paramref name="units"/> (one at least), and whether that is all of the
        /// part. Read as far as it is taken, whatever the reserve holds. Rows the store takes for equal by their key are never parted.
        /// </summary>
        /// <param name="preview">Only looked at (<see cref="PreviewRecovery"/>): goes on past what the recovery waits for.</param>
        private static (List<RecoveryPart> Found, bool All) Next(ReserveRecovery r, long units, Block block, bool preview = false)
        {
            var sizes = new BlockWriteLimit.RowSizes(block.Height);
            string from = r.Reserve, to = r.Recovery;
            (List<RecoveryPart>, bool) Read<T>(ILiteCollection<T> rows, string index, string start, Func<T, string> placeOf, Func<T, bool> isIts, Func<T, long> unitsOf, Func<T, Task> move)
            {
                var (found, sum, after) = (new List<RecoveryPart>(), 0L, r.After.Length == 0 ? start : r.After);
                return NodeStateFaultException.OnRead("what a reserve's recovery moves", () =>
                {
                    foreach (var row in rows.Query().Where(DbQuery.Between(index, after, from + "|zzzz")).OrderBy(BsonExpression.Create(index)).ToEnumerable())
                    {
                        var place = placeOf(row);
                        if (ChangeOrder.Compare(place, after) == 0) continue;
                        if (sum >= units && ChangeOrder.Compare(place, found[^1].Place) != 0) return (found, false);
                        // The store compares without regard to letter case: another address's row among them is passed over, and counts for its reading.
                        // The ledger balance and the contract itself must stay until the due send has had its
                        // turn. Wait here, before a later send or the sweep of all positions can take either.
                        if (!preview && row is ReserveTransactions send && send.FromAddress == from && send.TransactionType != TransactionType.TX
                            && PayeeComesFirst(r, send)) return (found, false);
                        var its = isIts(row);
                        var part = new RecoveryPart(place, its ? unitsOf(row) : 1, its ? () => move(row) : () => PassedOver(from, row), its || row is ReserveTransactions { FromAddress: var sender } && sender == from ? row : null);
                        found.Add(part);
                        sum += part.Units;
                    }
                    return (found, true);
                });
            }
            var contracts = SmartContractStateTrei.GetSCST();
            switch (r.Part)
            {
                case ReserveRecovery.Parts.Waiting:
                    return Read(ReserveTransactions.GetReserveTransactionsDb() ?? throw new System.IO.IOException("The reserve transactions store is not open."),
                        WaitingIndex, from, row => WaitingPlace(row.FromAddress, row.ConfirmTimestamp, row.Hash),
                        row => row.FromAddress == from && TakesBack(r, row), row => sizes.OfWaiting(row, to), row => TakeBackWaiting(row, block.StateRoot, block.Height, block.Timestamp, since: r.Height));
                case ReserveRecovery.Parts.Contracts:
                    return Read(contracts, ContractsIndex, from, sc => sc.OwnerAddress + "|" + UidPlace(sc.SmartContractUID), sc => sc.OwnerAddress == from, BlockWriteLimit.UnitsOfHandingOver, async sc =>
                    {
                        if (await LockedForHandoverWhileYoung(sc, contracts, from, to, block.Height, block.Timestamp, r.Height)) return;
                        CarryOwnerPosition(sc, to);
                        (sc.OwnerAddress, sc.NextOwner, sc.IsLocked) = (to, null, false);
                        await WriteContractStateAsync(contracts, sc);
                        RecordFollowsOwner(sc.SmartContractUID, to, block.Height);
                        RecoveryReceipts.Note(ContractItem(sc));
                    });
                case ReserveRecovery.Parts.Tokens:
                    // A reserve cannot pause, mint or hand a token contract on: without this its owner's powers were stuck for good (round 28).
                    return Read(contracts, TokensIndex, from, sc => sc.TokenDetails!.ContractOwner + "|" + UidPlace(sc.SmartContractUID), sc => sc.TokenDetails!.ContractOwner == from, BlockWriteLimit.UnitsOfHandingOver, async sc =>
                    {
                        sc.TokenDetails!.ContractOwner = to;
                        await WriteContractStateAsync(contracts, sc);
                        RecoveryReceipts.Note(ContractItem(sc, ownership: true));
                    });
                default:
                    return Read(VaultLedgerStore.Entries(), PositionsIndex, from, entry => entry.Address + "|" + entry.Id, entry => entry.Address == from, _ => BlockWriteLimit.VaultInTransfer, entry =>
                    {
                        RecoveryReceipts.Note(PositionItem(entry.ContractUid, entry.Balance, ApplyVBTCV2LedgerPair(entry.ContractUid, from, to, entry.Balance, $"RECOVERY:{from}"))); // (the index holds none of zero)
                        return Task.CompletedTask;
                    });
            }
        }

        /// <summary>A payment the recovery does not take back goes to whom it was sent: its owner is told.</summary>
        private static Task PassedOver(string reserve, object? row)
        {
            if (row is ReserveTransactions send && send.FromAddress == reserve) RecoveryReceipts.Note(RecoveryItem.Of(send).As(RecoveryItem.Outcomes.ToPayee));
            return Task.CompletedTask;
        }

        /// <summary>What a row of a recovery's <paramref name="part"/> is, for its owner.</summary>
        private static RecoveryItem? ItemOf(ReserveRecovery.Parts part, object? row) => row switch
        {
            ReserveTransactions send => RecoveryItem.Of(send),
            SmartContractStateTrei sc => ContractItem(sc, ownership: part == ReserveRecovery.Parts.Tokens),
            VaultLedgerEntry entry => RecoveryItem.Of(RecoveryItem.Kinds.Vbtc, entry.ContractUid, entry.Balance),
            _ => null,
        };

        // ── A Recover() and the blocks after it ──────────────────────────────────────────────────────────────────

        /// <summary>A Recover() is applied: the balances move, and a row says that the rest goes on from the next block (<see cref="StepRecoveries"/>).</summary>
        private static async Task StartRecovery(string reserve, string recoveryAddress, Block block, RecoveryTokens? named)
        {
            try
            {
                try
                {
                    await MoveReserveBalancesDebitFirst(GetSpecificAccountStateTrei(reserve)!, GetSpecificAccountStateTrei(recoveryAddress), recoveryAddress, block.StateRoot,
                        block.Height, GetAccountStateTrei(), named, keepLocked: true);
                }
                catch (Exception ex) when (IsTransactionDataFault(ex)) { RecoverPartFailed(reserve, "balances", ex); }
                new ReserveRecovery { Id = ReserveRecovery.IdOf(reserve), Reserve = reserve, Recovery = recoveryAddress, Height = block.Height, Timestamp = block.Timestamp, Open = true,
                    PayBefore = ReserveSettlement.ParentTime(block.Height),
                    // With the block's own hash, which is not known before the block is made; that of the block before it is known to who sends the Recover().
                    Drawn = BtcWithdrawals.TurnOf($"{block.Height}|{block.Hash}|{reserve}") }.Save();
            }
            catch (Exception ex) { NoteApplyStepFailed(block.Height, ex); } // a fault of this node's storage is flagged (fourth review, round 6)
        }

        /// <summary>
        /// A block's start: the recoveries of earlier blocks go on. The one that has waited longest has half of the block's units: whatever is
        /// begun after it, however much, cannot keep it waiting. The others, and it, have the rest in an order drawn for the
        /// block, which nobody can choose a reserve's name for ahead: each an even share of what is left, and what some do not need goes to
        /// those that still have something. With so many that the least share does not reach all, the others have their turn in a
        /// later block. A block comes to so many only (BlockWriteLimit.RecoveriesPerBlock), half of them those that have waited longest, and
        /// reads no more than those (ReserveRecovery.ForABlock).
        /// </summary>
        internal static async Task StepRecoveries(Block block)
        {
            if (block.Height < Globals.BlockWriteLimitHeight) return;
            lock (_recoveriesEnded) _recoveriesEnded.Clear();
            var chosen = ReserveRecovery.ForABlock(BlockWriteLimit.RecoveriesPerBlock / 2, BtcWithdrawals.TurnOf($"{block.Height}|{block.PrevHash}|chosen"));
            if (chosen.Count == 0) return;
            var turns = chosen.OrderBy(r => BtcWithdrawals.TurnOf($"{block.Height}|{block.PrevHash}|turn|{r.Reserve}"), StringComparer.Ordinal).ToList();
            long left = BlockWriteLimit.RecoveryUnitsPerBlock;
            // All of its share, or its last. One that fails has no other turn in this block, and the others go on.
            async Task Turn(ReserveRecovery r, long share)
            {
                RecoveryReceipts.GoesOn(r);
                try
                {
                    var (used, waiting) = await GoOn(r, share, block);
                    left -= used;
                    if (waiting) turns.Remove(r);
                }
                catch (Exception ex) when (IsTransactionDataFault(ex))
                {
                    turns.Remove(r);
                    RecoveryReceipts.HeldUp(RecoveryReceipt.Holds.AFault);
                    LogPartFailed(r.Reserve, $"{r.Part} after {r.After}", ex);
                }
                if (!r.Open) turns.Remove(r);
            }
            await Turn(chosen[0], left / 2);
            while (left > 0 && turns.Count > 0)
            {
                var round = turns.ToList();
                for (var i = 0; i < round.Count && left > 0; i++)
                    await Turn(round[i], Math.Max(BlockWriteLimit.LeastRecoveryUnits, left / (round.Count - i)));
            }
        }

        /// <summary>Moves up to <paramref name="units"/> more of what the recovery has left (past them by one thing at most), and ends it with the last. The units it took.</summary>
        private static async Task<(long Used, bool Waiting)> GoOn(ReserveRecovery r, long units, Block block)
        {
            var left = units;
            while (r.Part != ReserveRecovery.Parts.Done && left > 0)
            {
                var (found, all) = Next(r, left, block);
                if (!all && found.Count == 0)
                {
                    r.Save();
                    RecoveryReceipts.HeldUp(RecoveryReceipt.Holds.PaymentsDueFirst);
                    return (units - left, true);
                }
                using var vaultFigures = r.Part == ReserveRecovery.Parts.Waiting ? VaultFigureReads.Open(settling: true) : null;
                foreach (var part in found)
                {
                    // What a row's data makes throw does so on every node: that one stays where it is, and the others go on.
                    try { await part.Move(); }
                    catch (Exception ex) when (IsTransactionDataFault(ex)) { RecoverPartFailed(r.Reserve, $"{r.Part} at {part.Place}", ex, ItemOf(r.Part, part.Row)); }
                    r.After = part.Place;
                    left -= part.Units;
                }
                if (all) (r.Part, r.After) = (r.Part + 1, "");
            }
            if (r.Part == ReserveRecovery.Parts.Done)
            {
                r.Open = false;
                // With a line, each payment releases its own lock in TakeBackWaiting or when paid.
                // Zeroing the rest would release the locks of the payee's still pending payments too.
                if (r.Height < Globals.ReserveSettlementHeight && r.Reserve != r.Recovery && GetSpecificAccountStateTrei(r.Reserve) is { LockedBalance: not 0M } row)
                {
                    row.LockedBalance = 0M;
                    await Written(GetAccountStateTrei().UpdateSafeAsync(row), "rsrvAccount");
                }
                lock (_recoveriesEnded) _recoveriesEnded.Add((block.Height, r.Reserve, r.Recovery));
                if (block.Height > r.Height + 1) LogUtility.Log($"Block {block.Height}: the recovery of {r.Reserve} to {r.Recovery} begun at block {r.Height} is complete.", "StateData.StepRecoveries()");
            }
            r.Save();
            return (units - left, false);
        }

        private static readonly List<(long Height, string Reserve, string Recovery)> _recoveriesEnded = new();

        /// <summary>The recoveries that ended in this block, for this node's wallet: the reserve and the recovery address of each.</summary>
        internal static List<(string Reserve, string Recovery)> RecoveriesEndedIn(long height)
        {
            lock (_recoveriesEnded) return _recoveriesEnded.Where(e => e.Height == height).Select(e => (e.Reserve, e.Recovery)).ToList();
        }

        // ── What waits while it goes on ──────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Whether the recovery takes this waiting row back, now or when it comes to it: it does not go out meanwhile. Not a VFX payment
        /// that had fallen due when the reserve was recovered: its amount had left the balance, and it is its payee's (fifth review,
        /// rounds 29 and 30). Once a signed wait applies, the reserve can take back a payment still waiting for
        /// checkpoints. Once the parent qualified it for settlement, only the line has delayed it and the payee comes
        /// first. A transfer held for coins remains recoverable. The recovery's own handover is never recalled.
        /// </summary>
        internal static bool TakesBack(ReserveRecovery r, ReserveTransactions row) =>
            !PayeeComesFirst(r, row)
            && (r.Height >= Globals.SignedReserveWaitHeight || row.TransactionType != TransactionType.TX
                || row.ConfirmTimestamp > LedgerIntegrityRules.NowForAgeRules(r.Timestamp) || !PathAuditRulesAtTime(row.ConfirmTimestamp))
            && !row.Hash.StartsWith(HandoverHash, StringComparison.Ordinal);

        private static bool PayeeComesFirst(ReserveRecovery r, ReserveTransactions row) =>
            ReserveSettlement.WaitsForItsTurn(row, r.PayBefore, mayRecallHeld: true);
    }
}
