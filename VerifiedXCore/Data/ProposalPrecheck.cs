using System;
using System.Collections.Generic;
using System.Linq;
using VerifiedXCore.Bitcoin.Attestation;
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

        /// <summary>
        /// The token calls a paused token contract refuses (TransactionValidatorService: "Contract is paused"); a TokenMint() from
        /// Globals.TokenMintRulesHeight (LedgerIntegrityRules.TokenMintRefusal).
        /// </summary>
        private static readonly HashSet<string> PausedRefused = new(StringComparer.Ordinal)
        {
            "TokenContractOwnerChange()", "TokenBanAddress()", "TokenTransfer()", "TokenBurn()", "TokenVoteTopicCreate()", "TokenVoteTopicCast()", "TokenMint()",
        };

        private readonly long _height;
        private readonly Dictionary<string, bool> _paused = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string?> _creations = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, (string? Refusal, string? MovedOwner)> _references = new(StringComparer.Ordinal);

        /// <param name="height">The height of the block the proposal is for.</param>
        public ProposalPrecheck(long height) => _height = height;

        private readonly string _tip = CandidateFacts.TipNow();
        private readonly HashSet<string> _retired = new(StringComparer.Ordinal);
        private readonly HashSet<string> _notBurnable = new(StringComparer.Ordinal);

        /// <summary>During this proposal the first full check can establish a contract fact for other payments.
        /// For Mint() only a confirmed stored header distinguishes a frozen contract from a refused submitted body.</summary>
        internal void CheckedPayment(Transaction tx, string? refusal, string? frozenUid = null)
        {
            if (tx.TransactionType != TransactionType.TX || _tip != CandidateFacts.TipNow()) return;
            if (refusal != LedgerIntegrityRules.VbtcV1RetiredMessage && refusal != LedgerIntegrityRules.VaultBurnRefusal) return;
            var (function, uid) = CandidateFacts.Of(tx).PaymentCall;
            if (string.IsNullOrEmpty(uid)) return;
            if (refusal == LedgerIntegrityRules.VaultBurnRefusal && function == "Burn()") _notBurnable.Add(uid);
            if (refusal == LedgerIntegrityRules.VbtcV1RetiredMessage && _height >= Globals.VbtcV1RetirementHeight
                && (function != "Mint()" || uid == frozenUid)
                && (function == null || !LedgerIntegrityRules.VbtcV1OnlyFunctions.Contains(function)))
                _retired.Add(uid);
        }

        internal string? PaymentRefusal(CandidateFacts facts)
        {
            var (function, uid) = facts.PaymentCall;
            if (string.IsNullOrEmpty(uid) || _tip != CandidateFacts.TipNow()) return null;
            if (_retired.Contains(uid)) return LedgerIntegrityRules.VbtcV1RetiredMessage;
            if (function == "Burn()" && _notBurnable.Contains(uid)) return LedgerIntegrityRules.VaultBurnRefusal;
            return null;
        }

        /// <summary>
        /// Why <paramref name="tx"/> can no longer be valid, as its full check would find it, or null. The sender's balance (one
        /// state row) is read first; what the rules read of the Data comes from <see cref="CandidateFacts"/>, read once from the
        /// text, so a look costs the same however much its sender wrote.
        /// </summary>
        public string? DeadReason(Transaction tx) => tx == null ? null : DeadReason(tx, CandidateFacts.Of(tx));

        internal string? DeadReason(Transaction tx, CandidateFacts facts)
        {
            if (tx == null)
                return null;
            if (VerifiedXCore.Bitcoin.Attestation.BtcAttestTx.IsAttestationType(tx.TransactionType))
                return facts.FormRefusal; // otherwise judged by their own rules
            if (facts.FormRefusal is { } tooLarge)
                return tooLarge; // a Recover() larger than a wallet writes one
            // Text written as a date that no date can hold: the full check refuses it in a mempool and a proposal at every height.
            if (facts.DateTextRefusal is { } dateText && !VerifiedXCore.Bitcoin.FROST.SignedRequestCarry.GoesBackAsMined(tx))
                return dateText;
            // The producer's own first check (signature, then balance) deletes one whose sender cannot pay what it spends. The
            // same row of the sender says too whether a reserve's send would leave less than the reserve must keep, which the
            // full check refuses for good.
            if (!PrivateTransactionTypes.IsZkAuthorizedPrivate(tx.TransactionType) && !string.IsNullOrEmpty(tx.FromAddress))
            {
                var from = StateData.GetSpecificAccountStateTrei(tx.FromAddress);
                if ((from?.Balance ?? 0M) < tx.Amount + tx.Fee)
                    return "its sender's balance does not cover its amount and fee";
                if (tx.TransactionType is TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT or TransactionType.VBTC_V2_VALIDATOR_REGISTER
                    && (from?.Balance ?? 0M) < ValidatorService.ValidatorRequiredAmount())
                    return "its sender no longer holds the validator balance";
                // Use the same sender row and token spelling as the full TokenTransfer check.
                // Other transactions taken in this proposal must not change this balance.
                if (facts.Dispatched.Function == "TokenTransfer()")
                    foreach (var (key, amount) in facts.Debits)
                        if (key.Kind == SameBlockDebitGuard.LedgerKind.Token && key.Holder == tx.FromAddress
                            && key.ContractUid == facts.Dispatched.ContractUID
                            && (from?.TokenAccounts?.FirstOrDefault(t => t.SmartContractUID == key.ContractUid)?.Balance ?? 0M) < amount)
                            return "its sender's token balance does not cover the transfer";
                if (from != null && ReserveFloorApplies(tx, facts) && TransactionValidatorService.ReserveFloorRefusal(tx, from.Balance) is { } belowTheFloor)
                    return belowTheFloor;
            }
            // Every rule of the full check that a transaction valid when it came can fail by waiting (ClockRules.Dying).
            if (ClockRules.ProducerRefusal(tx, facts.Clock) is { } byTheClock)
                return byTheClock;
            if (CallsAPausedToken(tx, facts))
                return "its token contract is paused";
            // A creation of a contract the state already holds (another's, a burned one's, a watched vault's, one minted): the
            // full check refuses it before any code is read (LedgerIntegrityRules.CreationRefusedByState), read once a contract and sender.
            if (CreationRefused(tx, facts) is { } created)
                return created;
            // A contract it names in another spelling than the stored one (minted since it came): the full check refuses it for
            // good (LedgerIntegrityRules.ContractUids), with the same look-up of each id, one indexed row an id.
            if (NamesAContractInAnotherSpelling(tx, facts) is { } inexact)
                return inexact;
            if (_height >= Globals.WithdrawalUniqueIdRulesHeight && facts.WithdrawalKey is { } request)
                foreach (var vault in request.Vaults)
                    if (Bitcoin.Models.VBTCWithdrawalRequest.UniqueIdReuseError(tx.FromAddress, request.Id, vault, tx.Hash, _height) is { } reused)
                        return reused;
            if (WithdrawalExceedsBalance(tx, facts))
                return "its sender's vBTC balance does not cover the withdrawal";
            // A bridge transaction whose Allocations the block's guard cannot read, or that names a lock it does not draw on, is
            // evicted by the producer's own loop before any claim (TransactionData.ProcessTxPool).
            if (VerifiedXCore.Bitcoin.Services.BridgeIntraBlockGuard.AppliesTo(tx.TransactionType) && (facts.BridgeUnreadable ?? facts.BridgeNamesLockNotDrawn) is { } bridge)
                return bridge;
            return null;
        }

        /// <summary>
        /// The reserve's sends the full check holds to the 0.5 VFX a reserve keeps (TransactionValidatorService.ReserveFloorRefusal):
        /// those of a reserve's types but its Register(), CallBack() and Recover(), which the full check judges by their own rules.
        /// </summary>
        private static bool ReserveFloorApplies(Transaction tx, CandidateFacts facts) =>
            tx.FromAddress.StartsWith("xRBX") && tx.TransactionType is TransactionType.TX or TransactionType.RESERVE or TransactionType.NFT_TX
                or TransactionType.FTKN_TX or TransactionType.TKNZ_TX or TransactionType.SC_TX or TransactionType.VBTC_V2_TRANSFER
            && !(tx.TransactionType == TransactionType.RESERVE && facts.Clock.Function is "Register()" or "CallBack()" or "Recover()");

        /// <summary>Ordinary rows stop here. A withdrawal checks all its inputs, up to its own limit.</summary>
        internal const int MostNamedIdsAsked = 8;

        /// <summary>
        /// Why the full check refuses <paramref name="tx"/> for a contract id it names in another spelling than the stored
        /// contract's (LedgerIntegrityRules.InexactReference, which the full check asks of each id but the one it creates), or
        /// null: each id within the applicable limit is looked up once per proposal.
        /// </summary>
        private string? NamesAContractInAnotherSpelling(Transaction tx, CandidateFacts facts)
        {
            // The bridge committee's own transactions, which may name a vault for each lock, are judged by their own rules first,
            // for their kind and their sender (TransactionValidatorService.ContractsNamedRefusal), before any contract is read;
            // so is one that names more contracts than its kind takes, which the full check refuses for that before any look-up.
            if (facts.NamedUids.Length == 0 || facts.OverContractsNamed || TransactionValidatorService.NamesAVaultForEachLock(tx.TransactionType)) return null;
            var created = facts.CreatedAt(tx, _height);
            var limit = tx.TransactionType == TransactionType.VBTC_V2_WITHDRAWAL_REQUEST
                ? Bitcoin.Services.VBTCService.MaxMultiWithdrawalInputs : MostNamedIdsAsked;
            var asked = 0;
            foreach (var uid in facts.NamedUids)
            {
                if (uid == created) continue;
                if (asked++ == limit) return null;
                if (!_references.TryGetValue(uid, out var reference))
                {
                    var (stored, owner) = SmartContractStateTrei.ProposalReference(uid);
                    _references[uid] = reference = (LedgerIntegrityRules.ReferenceSpelling(uid, stored), owner);
                }
                if (reference.Refusal != null) return reference.Refusal;
            }
            return null;
        }

        // The spelling check already read the moved ledger owners. An owner can have a deposit
        // as well, so leave that input to the full check and continue with the other vaults.
        private bool WithdrawalExceedsBalance(Transaction tx, CandidateFacts facts)
        {
            if (tx.TransactionType != TransactionType.VBTC_V2_WITHDRAWAL_REQUEST || facts.OverContractsNamed
                || facts.Dispatched.Function is not ("VBTCWithdrawalRequest()" or Bitcoin.Services.VBTCService.MultiWithdrawalFunction)
                || !VaultLedgerStore.IsHolder(tx.FromAddress)) return false;

            var inputs = 0;
            foreach (var (key, amount) in facts.Debits)
            {
                if (key.Kind != SameBlockDebitGuard.LedgerKind.VbtcV2 || key.Holder != tx.FromAddress) continue;
                if (++inputs > Bitcoin.Services.VBTCService.MaxMultiWithdrawalInputs) return false;
                if (!_references.TryGetValue(key.ContractUid, out var reference) || reference.Refusal != null
                    || string.IsNullOrEmpty(reference.MovedOwner) || reference.MovedOwner == tx.FromAddress) continue;
                var id = VaultLedgerStore.EntryId(key.ContractUid, tx.FromAddress);
                if ((VaultLedgerStore.Entries().FindById(id)?.Balance ?? 0M) < amount) return true;
            }
            return false;
        }

        private string? CreationRefused(Transaction tx, CandidateFacts facts)
        {
            if (facts.CreatedAt(tx, _height) is not { } uid) return null;
            // Keyed by what the rule reads besides the state: the contract, the kind of creation and its sender.
            var key = $"{uid}\u001d{tx.TransactionType}\u001d{facts.ScFunction}\u001d{tx.FromAddress}";
            if (!_creations.TryGetValue(key, out var refusal))
                _creations[key] = refusal = LedgerIntegrityRules.CreationRefusedByState(tx, _height, uid, () => facts.ScFunction);
            return refusal;
        }

        private bool CallsAPausedToken(Transaction tx, CandidateFacts facts)
        {
            if (!LedgerIntegrityRules.ContractFunctionTypes.Contains(tx.TransactionType) || tx.TransactionType == TransactionType.VBTC_V2_CONTRACT_CREATE)
                return false;
            var (function, uid) = facts.Dispatched;
            if (function == null || uid == null || !PausedRefused.Contains(function)
                || (function == "TokenMint()" && _height < Globals.TokenMintRulesHeight))
                return false;
            if (!_paused.TryGetValue(uid, out var paused))
                _paused[uid] = paused = SmartContractStateTrei.IsTokenPaused(uid);
            return paused;
        }
    }
}
