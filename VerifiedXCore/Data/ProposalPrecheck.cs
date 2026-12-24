using System;
using System.Collections.Generic;
using VerifiedXCore.Models;
using VerifiedXCore.Privacy;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Data
{
    /// <summary>
    /// What a block producer can tell about a pool transaction cheaply, before its full check (TransactionData.ProcessTxPool):
    /// whether it can no longer be valid at all. Each answer is one the full check would also give, read from the transaction,
    /// the clock and one state row, so a pool of transactions that die together is cleared without a full check of each.
    /// Node-local: a block is judged as before.
    /// </summary>
    public sealed class ProposalPrecheck
    {
        /// <summary>What the producer does with a candidate before its full check.</summary>
        public enum Verdict
        {
            /// <summary>Checked in full.</summary>
            Check,
            /// <summary>It can no longer be valid: it leaves the pool unchecked.</summary>
            Dead,
            /// <summary>The block cannot take it beside what it took: it waits for a later block, unchecked.</summary>
            Waits,
            /// <summary>What it claims, the block claimed already: held, and offered again if the claim is given back.</summary>
            Held,
        }

        /// <summary>The token calls a paused token contract refuses (TransactionValidatorService: "Contract is paused").</summary>
        private static readonly HashSet<string> PausedRefused = new(StringComparer.Ordinal)
        {
            "TokenContractOwnerChange()", "TokenBanAddress()", "TokenTransfer()", "TokenBurn()", "TokenVoteTopicCreate()", "TokenVoteTopicCast()",
        };

        private readonly long _height;
        private readonly Dictionary<string, bool> _paused = new(StringComparer.Ordinal);

        /// <param name="height">The height of the block the proposal is for.</param>
        public ProposalPrecheck(long height) => _height = height;

        /// <summary>Why <paramref name="tx"/> can no longer be valid, as its full check would find it, or null.</summary>
        public string? DeadReason(Transaction tx)
        {
            if (tx == null || VerifiedXCore.Bitcoin.Attestation.BtcAttestTx.IsAttestationType(tx.TransactionType))
                return null; // judged by their own rules
            var now = TimeUtil.GetTime();
            if (TransactionData.IsTxTimestampStale(tx).GetAwaiter().GetResult())
                return "its timestamp is outside the time it is valid for";
            if (SameBlockDebitGuard.IsReserveRecover(tx) && SameBlockDebitGuard.RecoverSignatureTime(tx) is { } signed && now - 600 > signed)
                return "the Recover()'s recovery signature is past its ten minutes";
            if (MempoolEvictionUtility.CallBackDeadline(tx) is { } settles && settles <= now)
                return "the payment the CallBack() names has settled";
            if (CallsAPausedToken(tx))
                return "its token contract is paused";
            // A bridge transaction whose Allocations the block's guard cannot read, or that names a lock it does not draw on, is
            // evicted by the producer's own loop before any claim (TransactionData.ProcessTxPool).
            if (VerifiedXCore.Bitcoin.Services.BridgeIntraBlockGuard.UnreadableAllocationsRefusal(tx) is { } unreadable)
                return unreadable;
            if (VerifiedXCore.Bitcoin.Services.BridgeIntraBlockGuard.NamesLockItDoesNotDrawRefusal(tx) is { } namesLock)
                return namesLock;
            // The producer's own first check (signature, then balance) deletes one whose sender cannot pay what it spends.
            if (!PrivateTransactionTypes.IsZkAuthorizedPrivate(tx.TransactionType) && !string.IsNullOrEmpty(tx.FromAddress)
                && AccountStateTrei.GetAccountBalance(tx.FromAddress) < tx.Amount + tx.Fee)
                return "its sender's balance does not cover its amount and fee";
            return null;
        }

        private bool CallsAPausedToken(Transaction tx)
        {
            if (!LedgerIntegrityRules.ContractFunctionTypes.Contains(tx.TransactionType) || tx.TransactionType == TransactionType.VBTC_V2_CONTRACT_CREATE)
                return false;
            var (function, uid) = LedgerIntegrityRules.DispatchedCall(tx.Data, _height);
            if (function == null || uid == null || !PausedRefused.Contains(function))
                return false;
            if (!_paused.TryGetValue(uid, out var paused))
                _paused[uid] = paused = SmartContractStateTrei.IsTokenPaused(uid);
            return paused;
        }
    }
}
