using LiteDB;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Bitcoin.Attestation
{
    /// <summary>
    /// What a deep Bitcoin reorganisation undoes (docs/PLAN-vBTC-Bitcoin-Attestation.md, section 7). Blocks whose
    /// vault events were already applied are no longer part of Bitcoin: everything those events did is taken back,
    /// and the blocks of the branch that replaced them are then reported like any others.
    ///
    /// <list type="bullet">
    /// <item>A coin created in an orphaned block no longer exists. It is marked Orphaned and stops counting. If the
    /// same transaction confirms on the new branch, the coin comes back under the same outpoint.</item>
    /// <item>A coin spent in an orphaned block is unspent again, and held again for its withdrawal if that withdrawal
    /// is still to be paid.</item>
    /// <item>A withdrawal or bridge exit part that an orphaned block completed is back to pinned: the same
    /// transactions, the same coins, its completion and the credit that went with it reversed. When its transaction
    /// confirms on the new branch it is completed again.</item>
    /// <item>A pinned transaction whose coin no longer exists stays pinned. Its signatures may be out; nothing else
    /// is ever signed for that withdrawal, and it confirms when the coin's own transaction is back.</item>
    /// <item>A withdrawal that an orphaned block made void, or showed as released, stays closed. Its requester was
    /// refunded in a VFX block, and VFX blocks are not undone. Its coins are free again.</item>
    /// </list>
    ///
    /// What cannot be taken back is what happened on this chain because of an orphaned deposit: vBTC already sent on
    /// or withdrawn against it. Until that deposit confirms again the vault holds less than its ledger says, and the
    /// owner's figure carries the difference (it can be below zero, and block validation then refuses every debit by
    /// the owner). That is the cost of crediting a deposit that Bitcoin later dropped, and why deposits wait for
    /// <see cref="BtcAttestRules.Depth"/> confirmations.
    /// </summary>
    public static partial class BtcWithdrawals
    {
        /// <summary>
        /// Takes back everything the events of Bitcoin blocks above <paramref name="bitcoinHeight"/> did to coins and
        /// withdrawals. Runs inside block application; a function of state, so every node does the same.
        /// </summary>
        internal static void OnRewind(long bitcoinHeight, Transaction rewind, long vfxHeight, LiteDatabase? db = null)
        {
            using var applying = new ApplyingPins(vfxHeight, db);
            // A fault here is logged and passed on: the rewind then counts as not applied on this node and the node is
            // flagged (a rewind taken back half-way is state no other node has). It does not stop the chain.
            try
            {
                RewindStepForTests?.Invoke(vfxHeight);
                TakeBack(bitcoinHeight, rewind, vfxHeight, db);
            }
            catch (Exception ex)
            {
                VerifiedXCore.Data.StateData.NoteWithdrawalStoreStepFailed(vfxHeight, ex); // taking back writes the request rows
                ErrorLogUtility.LogError($"Bitcoin rewind to {bitcoinHeight} ({rewind?.Hash}) failed part-way: {ex}", "BtcWithdrawals.OnRewind()");
                throw;
            }
        }

        internal static Action<long>? RewindStepForTests;

        /// <summary>
        /// A bridge exit's part voided by a spend that this rewind drops, and still waiting to be fixed again on other coins:
        /// its earlier transaction can confirm again, so it is the part's payment again (its pins live, the part pinned on
        /// its coins), rather than a second transaction on other coins paying it twice.
        /// </summary>
        private static void ReviveVoidedExitParts(List<VaultCoinRow> touched, long bitcoinHeight, LiteDatabase? db)
        {
            var unspent = touched.Where(c => c.Status == VaultCoinStatus.Spent && c.SpentInHeight > bitcoinHeight && c.CreatedInHeight <= bitcoinHeight)
                .Select(c => c.Outpoint).ToHashSet(StringComparer.Ordinal);
            if (unspent.Count == 0) return;
            bool Available(string o) => unspent.Contains(o)
                || BtcAttestStore.Coin(o, db) is { } c && c.CreatedInHeight <= bitcoinHeight && c.Status is VaultCoinStatus.Unspent or VaultCoinStatus.Pinned;
            foreach (var reference in new SortedSet<string>(touched.Where(c => unspent.Contains(c.Outpoint)).SelectMany(RefsOn), StringComparer.Ordinal))
            {
                var row = BtcAttestStore.Withdrawal(reference, db);
                if (row == null || !row.IsBridgeExit || row.State != VaultWithdrawalState.Waiting || row.ReopenedAtBitcoinHeight == 0) continue;
                var revived = row.Pins.Where(p => p.Dead && !p.IsRelease && p.Inputs.Any(unspent.Contains) && p.Inputs.All(Available)).ToList();
                if (revived.Count == 0) continue;
                PaidByThemAgain(row, revived, bitcoinHeight, db);
                // Its other coins are held for it again; the coins this rewind frees are held by SetHolders below.
                foreach (var o in revived.SelectMany(p => p.Inputs).Distinct(StringComparer.Ordinal).Where(o => !unspent.Contains(o)))
                    HoldAgain(BtcAttestStore.Coin(o, db)!, row.Ref, db);
            }
        }

        /// <summary>A voided exit part's earlier transactions are its payment again; its coins are held for it by the caller.</summary>
        private static void PaidByThemAgain(VaultWithdrawalRow part, List<VaultPin> revived, long bitcoinHeight, LiteDatabase? db)
        {
            foreach (var pin in revived) pin.Dead = false;
            part.State = VaultWithdrawalState.Pinned;
            part.ClosedAtVfxHeight = 0;
            part.ReopenedAtBitcoinHeight = 0;
            part.WaitingReason = null;
            BtcAttestStore.SaveWithdrawal(part, db);
            ErrorLogUtility.LogError($"Bitcoin rewind to {bitcoinHeight}: the spend that voided the part of bridge exit {part.ExitBurnHash} on {part.SmartContractUID} is gone; its earlier transaction is its payment again.", "BtcWithdrawals.TakeBack()");
        }

        /// <summary>A coin that was not spent is held for a row whose transactions count again, beside whoever holds it now.</summary>
        private static void HoldAgain(VaultCoinRow coin, string reference, LiteDatabase? db)
        {
            var next = Copy(coin);
            if (coin.Status == VaultCoinStatus.Pinned && coin.PinnedToRef != null && coin.PinnedToRef != reference)
                next.AlsoPinnedTo = (coin.AlsoPinnedTo ?? new List<string>()).Where(r => r != reference).Append(reference).ToList();
            else if (coin.Status is VaultCoinStatus.Unspent or VaultCoinStatus.Pinned) { next.Status = VaultCoinStatus.Pinned; next.PinnedToRef = reference; }
            else AddHolder(next, reference); // it is not there now (orphaned), or frozen: held for the row again once it is back
            BtcAttestStore.SaveCoin(next, coin, db);
        }

        /// <summary>Adds a row to those recorded on a coin.</summary>
        private static void AddHolder(VaultCoinRow coin, string reference)
        {
            if (RefsOn(coin).Contains(reference, StringComparer.Ordinal)) return;
            if (coin.PinnedToRef == null) coin.PinnedToRef = reference;
            else coin.AlsoPinnedTo = (coin.AlsoPinnedTo ?? new List<string>()).Append(reference).ToList();
        }

        private static void TakeBack(long bitcoinHeight, Transaction rewind, long vfxHeight, LiteDatabase? db)
        {
            var touched = BtcAttestStore.CoinsTouchedAbove(bitcoinHeight, db).OrderBy(c => c.Outpoint, StringComparer.Ordinal).ToList();
            if (touched.Count == 0) return;
            using var rowReads = RowReadsOnce(db); // a row once until it is saved, not again for each of its coins
            var lostParts = ExitPartsLostAbove(bitcoinHeight, vfxHeight, db);

            // Completions that rested on an orphaned block.
            var completed = new SortedDictionary<string, VaultWithdrawalRow>(StringComparer.Ordinal);
            var held = new SortedDictionary<string, VaultWithdrawalRow>(StringComparer.Ordinal); // withdrawals held for a payment's booking, whose payment is dropped
            var settled = new Dictionary<string, VaultWithdrawalRow?>(StringComparer.Ordinal); // by reference, as first read: nothing is written until all are found; null: neither settled nor held
            foreach (var coin in touched.Where(c => c.Status == VaultCoinStatus.Spent && c.SpentInHeight > bitcoinHeight && c.PinnedToRef != null))
            {
                foreach (var reference in RefsOn(coin)) // after a takeover the one that was paid need not be the first
                {
                    if (!settled.TryGetValue(reference, out var row))
                        settled[reference] = row = BtcAttestStore.Withdrawal(reference, db) is { State: VaultWithdrawalState.Settled or VaultWithdrawalState.Held } read ? read : null;
                    if (row?.State == VaultWithdrawalState.Settled && row.SettledTxid == coin.SpentByTxid)
                        completed[row.Ref] = row;
                    if (row?.State == VaultWithdrawalState.Held && row.HeldForTxid == coin.SpentByTxid)
                        held[row.Ref] = row;
                }
            }
            // One held because the coin it waits for was lost (CloseWhatWaitsForLostCoins) is on none of the coins the payment spent, which may be another vault's.
            if (vfxHeight >= Globals.PaymentsOnOtherCoinsHeight)
            {
                var dropped = touched.Where(c => c.Status == VaultCoinStatus.Spent && c.SpentInHeight > bitcoinHeight).Select(c => c.SpentByTxid).OfType<string>().ToHashSet(StringComparer.Ordinal);
                if (dropped.Count > 0)
                    foreach (var row in BtcAttestStore.WithdrawalsInState(VaultWithdrawalState.Held, db).Where(r => r.HeldForTxid is { } by && dropped.Contains(by)))
                        held.TryAdd(row.Ref, row);
            }
            foreach (var row in completed.Values)
                Unsettle(row, bitcoinHeight, rewind, db);
            Dictionary<string, VaultCoinRow>? beforeReopening = null;
            if (held.Count > 0)
            {
                beforeReopening = new(StringComparer.Ordinal);
                var byOutpoint = touched.ToDictionary(c => c.Outpoint, StringComparer.Ordinal);
                var unspent = touched.Where(c => c.Status == VaultCoinStatus.Spent && c.SpentInHeight > bitcoinHeight).Select(c => c.Outpoint).ToHashSet(StringComparer.Ordinal);
                foreach (var row in held.Values)
                    ReopenHeld(row, byOutpoint, beforeReopening, unspent, bitcoinHeight, db);
            }

            ReviveVoidedExitParts(touched, bitcoinHeight, db);
            DropPaymentsAbove(bitcoinHeight, db); // kept payments confirmed in the dropped blocks (payment attribution)

            // Coins.
            var vaults = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var coin in touched)
            {
                var next = Copy(coin);
                var wasSpentAbove = (coin.Status == VaultCoinStatus.Spent || coin.Status == VaultCoinStatus.Frozen) && coin.SpentInHeight > bitcoinHeight; // a freeze too (#171)
                if (wasSpentAbove)
                {
                    next.SpentByTxid = null;
                    next.SpentInHeight = 0;
                    next.HoldersToClose = null; // those not closed yet hold it again
                }
                var isHeld = SetHolders(next, db); // the withdrawals still to be paid by a transaction that spends it
                if (coin.CreatedInHeight > bitcoinHeight)
                {
                    next.Status = VaultCoinStatus.Orphaned;          // a transaction pinned on it stays pinned on it
                }
                else if (wasSpentAbove)
                {
                    next.Status = isHeld ? VaultCoinStatus.Pinned : VaultCoinStatus.Unspent;
                    if (!isHeld && coin.PinnedToRef != null)
                        ErrorLogUtility.LogError($"Bitcoin rewind to {bitcoinHeight}: coin {coin.Outpoint} of vault {coin.SmartContractUID} was spent by {coin.SpentByTxid} in a block Bitcoin no longer contains, which had closed {string.Join(", ", RefsOn(coin))}. That stays closed; the coin is free again. A transaction once pinned for it can confirm now.",
                            "BtcWithdrawals.OnRewind()");
                }
                else
                {
                    continue; // created and spent at or below the height: untouched (not selected, in fact)
                }
                var stored = beforeReopening?.GetValueOrDefault(coin.Outpoint) ?? coin;
                var before = vfxHeight >= Globals.PaymentsOnOtherCoinsHeight ? stored : coin; // a dropped coin held again has nothing else that changes
                if (next.Status == before.Status && next.PinnedToRef == before.PinnedToRef && next.SpentByTxid == before.SpentByTxid && next.SpentInHeight == before.SpentInHeight
                    && RefsOn(next).SequenceEqual(RefsOn(before), StringComparer.Ordinal))
                    continue;
                BtcAttestStore.SaveCoin(next, stored, db);
                vaults.Add(coin.SmartContractUID);
            }

            ReviveLostExitParts(lostParts, bitcoinHeight, db);
            SCLogUtility.Log($"Bitcoin rewind to block {bitcoinHeight} ({rewind?.Hash}): {touched.Count} coin(s) of {vaults.Count} vault(s) taken back, {completed.Count} completion(s) reversed.", "BtcWithdrawals.OnRewind()");
            RetryWaiting(vaults, vfxHeight, db);
        }

        /// <summary>A completion that rested on an orphaned block: the withdrawal (or exit part) is to be paid again, by the same transactions.</summary>
        private static void Unsettle(VaultWithdrawalRow row, long bitcoinHeight, Transaction rewind, LiteDatabase? db)
        {
            var paidBy = row.SettledTxid;
            row.State = VaultWithdrawalState.Pinned;
            row.SettledTxid = null;
            row.ClosedAtVfxHeight = 0;
            // What it recorded as owed of its share goes with the settlement, unless it has been paid back already (a
            // reorganisation deeper than the share's wait). Then the row keeps the record, and a later settlement or
            // close counts it as given.
            var paidBack = row.ShareReturnedAtVfxHeight > 0 ? row.ShareReturnSats : 0;
            if (row.ShareReturnedAtVfxHeight == 0)
            {
                if (row.ShareReturnSats > 0) BtcAttestStore.AddShareOwed(row.SmartContractUID, -row.ShareReturnSats, db);
                row.ShareReturnSats = 0;
                row.ShareReturnDueBitcoinHeight = 0;
            }
            BtcAttestStore.SaveWithdrawal(row, db);

            if (row.IsBridgeExit)
            {
                BtcAttestStore.AddSettledExit(row.SmartContractUID, -(row.AmountSats - paidBack), db);
                var exit = VBTCBridgeBtcExitState.GetByBurnHash(row.ExitBurnHash ?? "");
                if (exit != null && IsPartOf(row, exit) && exit.IsComplete && !exit.IsFailedRecord)
                {
                    exit.IsComplete = false;
                    exit.BtcTxHash = null;
                    VBTCBridgeBtcExitState.Update(exit);
                }
                // The burn stays consumed: Bitcoin was paid for it once and its exit is open again, so nothing else may use it.
                SCLogUtility.Log($"Bitcoin rewind to block {bitcoinHeight}: the part of bridge exit {row.ExitBurnHash} on vault {row.SmartContractUID} is no longer paid ({paidBy} was in a block Bitcoin dropped); it is pinned again.", "BtcWithdrawals.Unsettle()");
                return;
            }

            if (row.IsSweep)
            {
                // Its fee is no longer paid: the vault holds its old key's coin again, and the sweep is fixed again.
                var paid = row.Pins.FirstOrDefault(p => p.Txid == paidBy);
                if (paid != null) BtcAttestStore.AddSweepFee(row.SmartContractUID, -paid.FeeSats, db);
                SCLogUtility.Log($"Bitcoin rewind to block {bitcoinHeight}: sweep {row.Ref} of vault {row.SmartContractUID} is no longer settled ({paidBy} was in a block Bitcoin dropped); it is pinned again.", "BtcWithdrawals.Unsettle()");
                return;
            }

            var request = VBTCWithdrawalRequest.GetByTransactionHash(row.RequestHash, row.SmartContractUID);
            if (request == null)
                // As in Settle: gone only by a fault of this node's store. OnRewind reports it and passes it on.
                throw new System.IO.IOException($"Withdrawal {row.Ref} was un-completed by a Bitcoin rewind but its request row is missing.");
            var wasCompleted = request.IsCompleted && request.Status == VBTCWithdrawalStatus.Completed;
            request.Status = VBTCWithdrawalStatus.Requested;
            request.IsCompleted = false;
            request.BTCTxHash = null;
            VBTCWithdrawalRequest.Save(request, true);
            if (wasCompleted) VaultFigures.AddCompleted(row.SmartContractUID, -request.Amount, db);
            VaultFigures.OnWithdrawalUnpaid(row, db); // its rate leaves the sweep rate's samples
            VBTCWithdrawalRequest.SaveCompletionRecord(request.TransactionHash, request.SmartContractUID, null, null);
            NoteOnLocalRecordReopened(request);
            SCLogUtility.Log($"Bitcoin rewind to block {bitcoinHeight}: vBTC withdrawal {row.RequestHash} on {row.SmartContractUID} is no longer completed ({paidBy} was in a block Bitcoin dropped); it is pinned again.", "BtcWithdrawals.Unsettle()");
        }

        /// <summary>The wallet's own record of the vault (display only) shows the withdrawal as active again and no longer lists it as paid.</summary>
        private static void NoteOnLocalRecordReopened(VBTCWithdrawalRequest request)
        {
            using var own = VerifiedXCore.Data.NodeStateFaultException.ReadingOwnRecord();
            try
            {
                var local = VBTCContractV2.GetContract(request.SmartContractUID);
                if (local == null) return;
                local.WithdrawalHistory?.RemoveAll(h => h.RequestHash == request.TransactionHash);
                local.WithdrawalStatus = VBTCWithdrawalStatus.Requested;
                local.ActiveWithdrawalRequestHash = request.TransactionHash;
                local.ActiveWithdrawalAmount = request.Amount;
                local.ActiveWithdrawalBTCDestination = request.BTCDestination;
                local.ActiveWithdrawalFeeRate = request.FeeRate;
                local.ActiveWithdrawalRequestTime = request.Timestamp;
                VBTCContractV2.UpdateContract(local);
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"The wallet's record of vault {request.SmartContractUID} could not be updated after withdrawal {request.TransactionHash} was re-opened: {ex.Message}", "BtcWithdrawals.NoteOnLocalRecordReopened()");
            }
        }
    }
}
