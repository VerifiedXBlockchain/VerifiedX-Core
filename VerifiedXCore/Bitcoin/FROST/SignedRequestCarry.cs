using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using LiteDB;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Bitcoin.FROST
{
    /// <summary>
    /// A withdrawal request this validator gave a share for, carried over a rewind that removes its block. The share is
    /// out: the Bitcoin transaction stays payable whatever this chain does, so the request must stand on the chain the
    /// node ends up on, or its escrow is given back as if nothing had been paid. The request is the requester's own
    /// signed transaction; it is put back in the mempool, as a node does with what a replaced block held, and mined
    /// again by the ordinary rules. A validator's rule, not a block's: a node that gave no share holds nothing.
    /// A vault's re-key goes the same way on every validator: Bitcoin may already have been paid to the key it made (a
    /// sweep, a fee bump's change, a released coin), and only a chain that records that key can move it again.
    /// </summary>
    public static class SignedRequestCarry
    {
        public class Carried
        {
            public long Id { get; set; }
            public string TxHash { get; set; } = string.Empty;
            public string TxJson { get; set; } = string.Empty;
            public long RemovedAtHeight { get; set; }
            public long HeldAt { get; set; }
            public int Attempts { get; set; }
            public string LastRefusal { get; set; } = string.Empty;
            /// <summary>The operator was told that it is held past <see cref="GiveUpSeconds"/>.</summary>
            public bool Told { get; set; }
        }

        public const string CollectionName = "rsrv_frost_signed_requests_carried";

        private static ILiteCollection<Carried>? Coll()
        {
            var db = DbContext.DB_vBTC;
            if (db == null) return null;
            var c = db.GetCollection<Carried>(CollectionName);
            c.EnsureIndex(x => x.TxHash, false);
            return c;
        }

        /// <summary>Whether this node may put a transaction back now: at the network's height, on a moving chain. Replaceable for tests.</summary>
        internal static Func<bool> AtNetworkHeight = () => Services.VBTCCancellationVoteService.NodeIsAtNetworkHeight().Ready;
        /// <summary>Whether this validator gave a share for a request; throws when its evidence cannot be read. Replaceable for tests.</summary>
        internal static Func<string, bool> SignedFor = FrostSignedWithdrawalEvidence.AnyFor;
        /// <summary>Sends a transaction this node put back in its mempool to its peers. Replaceable for tests.</summary>
        internal static Func<Transaction, Task> Broadcast = P2P.P2PClient.SendTXMempool;

        /// <summary>The requests held now.</summary>
        public static List<Carried> Held() => Coll()?.FindAll().ToList() ?? new List<Carried>();

        /// <summary>The transaction a row holds; null when it cannot be read back.</summary>
        private static Transaction? TransactionOf(Carried row)
        {
            try { return JsonConvert.DeserializeObject<Transaction>(row.TxJson); } catch { return null; }
        }

        /// <summary>How long a request is held before this validator stops trying to put it back and reports it.</summary>
        internal const long GiveUpSeconds = 3 * 24 * 60 * 60;

        /// <summary>
        /// Whether a transaction past the age limit stays in this node's mempool: a withdrawal request held here, once a key
        /// holder's block may carry it at any age (Globals.VreeActivationHeight). Before that height nothing is kept.
        /// </summary>
        public static bool KeepsPastTheAgeLimit(Transaction tx)
        {
            if (tx?.TransactionType != TransactionType.VBTC_V2_WITHDRAWAL_REQUEST || string.IsNullOrEmpty(tx.Hash)) return false;
            if (!LedgerIntegrityRules.AgedRequestRuleActive((Globals.LastBlock?.Height ?? -1) + 1)) return false;
            if (TimeUtil.GetTime() - tx.Timestamp > LedgerIntegrityRules.AgedRequestMaxAgeSeconds) return false;
            try { return Coll()?.Exists(x => x.TxHash == tx.Hash) == true; }
            catch { return false; }
        }

        /// <summary>
        /// Whether a request held here goes in again as it was mined, with text the pool otherwise refuses
        /// (ConsensusData.DateTextRefusal). Only while blocks take that text (below Globals.SameBlockReadsHeight); up to the age
        /// limit, past which no block below that height finds its vaults' key holders in it; and with no part of it standing on
        /// this chain or being booked, which those blocks do not see either. Otherwise its payment is booked (BookAsync).
        /// </summary>
        public static bool GoesBackAsMined(Transaction tx)
        {
            if (tx?.TransactionType != TransactionType.VBTC_V2_WITHDRAWAL_REQUEST || string.IsNullOrEmpty(tx.Hash)) return false;
            if ((Globals.LastBlock?.Height ?? 0) + 1 >= Globals.SameBlockReadsHeight || TimeUtil.GetTime() - tx.Timestamp > Globals.MaxTxAgeSeconds) return false;
            try
            {
                // The held copy, not what a sender put under its hash: that is not checked yet.
                var row = Coll()?.FindOne(x => x.TxHash == tx.Hash);
                if (row == null || TransactionOf(row)?.Data != tx.Data) return false;
                return !VerifiedXCore.Bitcoin.Services.VBTCService.GetVbtcV2WithdrawalOutflows(tx, asWritten: true).Any(o =>
                    VBTCWithdrawalRequest.GetByTransactionHash(tx.Hash, o.ScUid)?.RequestBlockHeight > 0
                    || VerifiedXCore.Bitcoin.Attestation.BtcAttestTxValidator.BookingOfRequestInMempool(tx.Hash, o.ScUid));
            }
            catch { return false; }
        }

        /// <summary>
        /// Holds the withdrawal requests in <paramref name="removed"/> that this validator gave a share for, before the
        /// blocks go. Returns how many were held, on disk. Throws when a request cannot be saved or the evidence cannot be read:
        /// the caller must not remove the blocks then, or a signed-for request would be lost with them.
        /// </summary>
        public static int Hold(IEnumerable<Block> removed)
        {
            var held = 0;
            var c = Coll() ?? throw new System.IO.IOException("the vBTC store is not open");
            var validates = !string.IsNullOrEmpty(Globals.ValidatorAddress) || AccountData.GetLocalValidator() != null;    // the address is not set yet when a start reverts
            foreach (var block in removed)
            {
                foreach (var tx in block.Transactions ?? new List<Transaction>())
                {
                    if (tx?.TransactionType == TransactionType.VBTC_V2_VAULT_REKEY && !string.IsNullOrEmpty(tx.Hash) && validates)
                    {
                        var kept = c.FindOne(x => x.TxHash == tx.Hash) ?? new Carried { TxHash = tx.Hash, HeldAt = TimeUtil.GetTime() };
                        kept.TxJson = JsonConvert.SerializeObject(tx);
                        kept.RemovedAtHeight = block.Height;
                        if (kept.Id == 0) c.Insert(kept); else c.Update(kept);
                        held++;
                        LogUtility.Log($"Vault re-key {tx.Hash} in block {block.Height} goes with the block; it is held to be put back in the mempool.", "SignedRequestCarry.Hold()");
                        continue;
                    }
                    if (tx?.TransactionType != TransactionType.VBTC_V2_WITHDRAWAL_REQUEST || string.IsNullOrEmpty(tx.Hash)) continue;
                    if (!SignedFor(tx.Hash)) continue;
                    var row = c.FindOne(x => x.TxHash == tx.Hash) ?? new Carried { TxHash = tx.Hash, HeldAt = TimeUtil.GetTime() };
                    row.TxJson = JsonConvert.SerializeObject(tx);
                    row.RemovedAtHeight = block.Height;
                    if (row.Id == 0) c.Insert(row); else c.Update(row);
                    held++;
                    var line = $"Withdrawal request {tx.Hash} in block {block.Height}, which this validator signed for, goes with the block; it is held to be put back in the mempool.";
                    LogUtility.Log(line, "SignedRequestCarry.Hold()");
                    ConsoleWriterService.Output(line);
                }
            }
            // The blocks are deleted for good after this, and what they held is then only here.
            if (held > 0 && StoreCheckpoint.OnDisk(DbContext.DB_vBTC, StoreCheckpoint.RepairWait) is { } why)
                throw new System.IO.IOException($"what is held is not known to be on disk: {why}");
            return held;
        }

        /// <summary>
        /// A booking of <paramref name="request"/> by a payment the chain keeps for one of its vaults, put in this node's
        /// mempool and sent on; null when there is none to make (before the booking height, no such payment yet, or it is
        /// booked already). NotNow: the mempool takes nothing for now, so one may be booked later.
        /// </summary>
        internal static async Task<(List<Transaction> Sent, bool NotNow)> BookAsync(Transaction request)
        {
            var (sent, notNow) = (new List<Transaction>(), false);
            var height = VerifiedXCore.Bitcoin.Services.VBTCService.NextBlockHeight;
            if (!VerifiedXCore.Bitcoin.Attestation.BtcPaymentBooking.Active(height)) return (sent, notNow);
            foreach (var scUID in VerifiedXCore.Bitcoin.Services.VBTCService.GetVbtcV2WithdrawalOutflows(request, asWritten: true).Select(o => o.ScUid).Distinct(StringComparer.Ordinal))
            {
                // A booking of this part already waiting: nothing more to send for it now.
                if (VerifiedXCore.Bitcoin.Attestation.BtcAttestTxValidator.BookingOfRequestInMempool(request.Hash, scUID)) continue;
                // Each payment that would pay it, the one this validator signed for it first, until its holders vouch for one.
                foreach (var payment in VerifiedXCore.Bitcoin.Attestation.BtcPaymentBooking.BookablePayments(request, scUID, height))
                {
                    if (VerifiedXCore.Bitcoin.Attestation.BtcAttestTxValidator.BookingInMempool(payment.Id)) continue; // another request's booking of it waits
                    var attestations = await VerifiedXCore.Bitcoin.Attestation.BtcPaymentBookingAttest.GatherAsync(payment, request.Hash);
                    var booking = VerifiedXCore.Bitcoin.Attestation.BtcPaymentBooking.Create(request, payment.SmartContractUID, payment.Txid, attestations);
                    var (ok, why) = await TransactionValidatorService.VerifyTX(booking);
                    if (!ok)
                    {
                        LogUtility.Log($"Payment {payment.Txid} of vault {scUID} for withdrawal request {request.Hash} not booked: {why}", "SignedRequestCarry.BookAsync()");
                        continue;
                    }
                    booking.TransactionRating = await TransactionRatingService.GetTransactionRating(booking);
                    var admission = MempoolEvictionUtility.Admit(booking, TransactionData.GetPool(), out _);
                    notNow |= admission == MempoolEvictionUtility.Admission.NotNow;
                    if (admission != MempoolEvictionUtility.Admission.Admitted) break;
                    try { await Broadcast(booking); } catch (Exception ex) { LogUtility.Log($"Sending payment booking {booking.Hash} on failed: {ex.Message}", "SignedRequestCarry.BookAsync()"); }
                    sent.Add(booking);
                    break;
                }
            }
            return (sent, notNow);
        }

        /// <summary>
        /// One pass over the held requests: one not on this chain is put back in the mempool and sent on; one that stands
        /// on this chain again is let go; one the chain can no longer take (before Globals.VreeActivationHeight, its
        /// timestamp past the age a block accepts; after it, held for <see cref="GiveUpSeconds"/> without being mined) is
        /// let go with the loss named, for the operator. Returns the hashes put back this pass.
        /// </summary>
        public static async Task<List<string>> ResubmitDueAsync()
        {
            var put = new List<string>();
            var c = Coll();
            if (c == null || c.Count() == 0 || !AtNetworkHeight()) return put;
            foreach (var row in c.FindAll().ToList())
            {
                try { await ResubmitAsync(c, row, put); }
                catch (Exception ex)
                {
                    // No verdict on this one now (a fault of this node, or it is reading as much contract code as it does at once):
                    // it is held for the next pass, and those after it have this one.
                    LogUtility.Log($"Held transaction {row.TxHash} could not be judged this pass: {ex.Message}", "SignedRequestCarry.ResubmitDueAsync()");
                }
            }
            return put;
        }

        private static async Task ResubmitAsync(ILiteCollection<Carried> c, Carried row, List<string> put)
        {
            var tx = TransactionOf(row);
            if (tx == null || string.IsNullOrEmpty(tx.Hash))
            {
                c.Delete(row.Id);
                ErrorLogUtility.LogError($"Held withdrawal request {row.TxHash} could not be read back; it is dropped.", "SignedRequestCarry.ResubmitDueAsync()");
                return;
            }
            if (tx.TransactionType == TransactionType.VBTC_V2_VAULT_REKEY)
            {
                if (await ResubmitRekeyAsync(c, row, tx) is { } sent) put.Add(sent);
                return;
            }
            // Held until it stands on every vault it withdraws from: mined again, or each vault's part booked.
            var vaults = VerifiedXCore.Bitcoin.Services.VBTCService.GetVbtcV2WithdrawalOutflows(tx, asWritten: true).Select(o => o.ScUid).Distinct(StringComparer.Ordinal).ToList();
            var standing = vaults.Select(v => VBTCWithdrawalRequest.GetByTransactionHash(tx.Hash, v)).ToList();
            if (standing.Count > 0 && standing.All(r => r != null && r.RequestBlockHeight > 0))
            {
                c.Delete(row.Id);
                LogUtility.Log($"Withdrawal request {tx.Hash} stands on this chain again at block {standing.Max(r => r!.RequestBlockHeight)}; no longer held.", "SignedRequestCarry.ResubmitDueAsync()");
                return;
            }
            var pool = TransactionData.GetPool();
            var heldTooLong = TimeUtil.GetTime() - row.HeldAt > GiveUpSeconds;
            if (!heldTooLong && pool.FindOne(x => x.Hash == tx.Hash) != null)
            {
                if (ConsensusData.DateTextRefusal(tx) == null || GoesBackAsMined(tx)) return;
                pool.DeleteManySafe(x => x.Hash == tx.Hash); // no block takes it any more: out, so its payment can be booked
            }

            var notNow = false;     // the mempool takes nothing for now: no verdict on the request
            var (ok, why) = heldTooLong ? (false, $"held for more than {GiveUpSeconds / 3600} hours without being mined") : await TransactionValidatorService.VerifyTX(tx);
            if (ok)
            {
                // Rated as the pool rates what it takes, or this node would never propose it.
                tx.TransactionRating = await TransactionRatingService.GetTransactionRating(tx);
                var admission = MempoolEvictionUtility.Admit(tx, pool, out var reason);
                notNow = admission == MempoolEvictionUtility.Admission.NotNow;
                if (admission != MempoolEvictionUtility.Admission.Admitted) { why = reason; ok = false; }
            }
            // Not mined again (it is too old, say): where the chain keeps the payment this validator signed for a vault's
            // part, the payment is booked against its requester instead, while the requester still holds what it asked for.
            // The request stays held until every part stands, so a part whose payment is reported later is booked then.
            if (!ok && !notNow)
            {
                (var booked, notNow) = await BookAsync(tx);
                if (booked.Count > 0)
                {
                    put.AddRange(booked.Select(b => b.Hash));
                    row.Attempts++;
                    row.LastRefusal = why ?? string.Empty;
                    c.Update(row);
                    LogUtility.Log($"Withdrawal request {tx.Hash} (removed with block {row.RemovedAtHeight}) could not be mined again ({why}); its payment is booked against its requester in {string.Join(", ", booked.Select(b => b.Hash))}.", "SignedRequestCarry.ResubmitDueAsync()");
                    return;
                }
            }
            if (ok)
            {
                try { await Broadcast(tx); } catch (Exception ex) { LogUtility.Log($"Sending held withdrawal request {tx.Hash} on failed: {ex.Message}", "SignedRequestCarry.ResubmitDueAsync()"); }
                put.Add(tx.Hash);
                LogUtility.Log($"Withdrawal request {tx.Hash} (removed with block {row.RemovedAtHeight}) is back in the mempool.", "SignedRequestCarry.ResubmitDueAsync()");
                return;
            }
            if (!notNow && (heldTooLong || await TransactionData.IsTxTimestampStale(tx)))
            {
                c.Delete(row.Id);
                var paid = string.Join(", ", FrostSignedWithdrawalEvidence.AllFor(tx.Hash).Select(e => $"{e.ScUID}: Bitcoin {e.BtcTxId}"));
                var line = $"Withdrawal request {tx.Hash} (removed with block {row.RemovedAtHeight}) could not be put back on this chain ({why}). " +
                           $"This validator signed its payment ({paid}), which may be paid while the request's escrow is not debited on this chain. Operator attention required.";
                ErrorLogUtility.LogError(line, "SignedRequestCarry.ResubmitDueAsync()");
                ConsoleWriterService.Output(line);
                return;
            }
            if (heldTooLong) TellOnce(row, $"Withdrawal request {tx.Hash}", why);
            row.Attempts++;
            row.LastRefusal = why ?? string.Empty;
            c.Update(row);
            LogUtility.Log($"Withdrawal request {tx.Hash} not put back yet ({why}); attempt {row.Attempts}.", "SignedRequestCarry.ResubmitDueAsync()");
        }

        /// <summary>One held past its time that only the mempool's want of room keeps here is kept, and the operator told of it once.</summary>
        private static void TellOnce(Carried row, string what, string? why)
        {
            if (row.Told) return;
            row.Told = true;
            var line = $"{what} (removed with block {row.RemovedAtHeight}) is not back on this chain after {GiveUpSeconds / 3600} hours, and this node's mempool takes nothing for it now ({why}). It is still held and tried again. Operator attention required.";
            ErrorLogUtility.LogError(line, "SignedRequestCarry.ResubmitDueAsync()");
            ConsoleWriterService.Output(line);
        }

        /// <summary>
        /// A held re-key: let go once the key it made is recorded on this chain (mined again, or recorded beside the current
        /// key as made on another branch, Globals.SiblingKeyHeight), otherwise put back in the mempool and sent on until it
        /// is, for <see cref="GiveUpSeconds"/>. It names no sender and carries no fee, and its ceremony proof is what it is
        /// judged by, so it is sent again under a new time: the mempool and blocks refuse a transaction past the age limit.
        /// Returns the hash put back, or null.
        /// </summary>
        private static async Task<string?> ResubmitRekeyAsync(ILiteCollection<Carried> c, Carried row, Transaction held)
        {
            var keyUid = VerifiedXCore.Bitcoin.Attestation.BtcRekey.TryParse(held.Data, out var rekey, out _) && rekey != null
                ? FrostDkgAttestation.ParseProof(rekey.DKGProof)?.ContractUID : null;
            var scripts = VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.Db?.GetCollection<VerifiedXCore.Bitcoin.Attestation.VaultDepositScriptRow>(VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.Scripts);
            if (string.IsNullOrEmpty(keyUid) || scripts?.Exists(x => x.KeyUID == keyUid) == true)
            {
                c.Delete(row.Id);
                LogUtility.Log($"Vault re-key {held.Hash} (removed with block {row.RemovedAtHeight}): its key {keyUid} is recorded on this chain; no longer held.", "SignedRequestCarry.ResubmitDueAsync()");
                return null;
            }
            // Held past GiveUpSeconds it is let go, unless the chain takes it now (tried once more first: a key a set named
            // before the last made becomes takeable only once its move finishes, BtcVaultKeys.SiblingTarget), or it is still
            // waiting for that move (BtcVaultKeys.HeldForItsMove): either way the Bitcoin paid to its key is not left waiting
            // for an operator.
            var givingUp = TimeUtil.GetTime() - row.HeldAt > GiveUpSeconds && !VerifiedXCore.Bitcoin.Attestation.BtcVaultKeys.HeldForItsMove(rekey!);
            var pool = TransactionData.GetPool();
            var data = held.Data;
            if (!givingUp && pool.Exists(x => x.TransactionType == TransactionType.VBTC_V2_VAULT_REKEY && x.Data == data)) return null;

            var tx = VerifiedXCore.Bitcoin.Attestation.BtcAttestTxValidator.Create(TransactionType.VBTC_V2_VAULT_REKEY, data);
            var notNow = false;     // the mempool takes nothing for now: this was not the last try
            var (ok, why) = await TransactionValidatorService.VerifyTX(tx);
            if (ok && pool.Exists(x => x.TransactionType == TransactionType.VBTC_V2_VAULT_REKEY && x.Data == data)) return null;   // already in, and takeable
            if (ok)
            {
                tx.TransactionRating = await TransactionRatingService.GetTransactionRating(tx);
                var admission = MempoolEvictionUtility.Admit(tx, pool, out var reason);
                notNow = admission == MempoolEvictionUtility.Admission.NotNow;
                if (admission != MempoolEvictionUtility.Admission.Admitted) { why = reason; ok = false; }
            }
            if (!ok && givingUp && !notNow)
            {
                c.Delete(row.Id);
                var line = $"Vault re-key {held.Hash} of {rekey!.ContractUID} (removed with block {row.RemovedAtHeight}) could not be recorded on this chain ({why}). Bitcoin paid to its key {keyUid} is not the vault's here. Operator attention required.";
                ErrorLogUtility.LogError(line, "SignedRequestCarry.ResubmitDueAsync()");
                ConsoleWriterService.Output(line);
                return null;
            }
            if (!ok)
            {
                if (givingUp) TellOnce(row, $"Vault re-key {held.Hash}", why);
                row.Attempts++;
                row.LastRefusal = why ?? string.Empty;
                c.Update(row);
                LogUtility.Log($"Vault re-key {held.Hash} not put back yet ({why}); attempt {row.Attempts}.", "SignedRequestCarry.ResubmitDueAsync()");
                return null;
            }
            try { await Broadcast(tx); } catch (Exception ex) { LogUtility.Log($"Sending held vault re-key {tx.Hash} on failed: {ex.Message}", "SignedRequestCarry.ResubmitDueAsync()"); }
            LogUtility.Log($"Vault re-key {held.Hash} (removed with block {row.RemovedAtHeight}) is back in the mempool as {tx.Hash}.", "SignedRequestCarry.ResubmitDueAsync()");
            return tx.Hash;
        }
    }
}
