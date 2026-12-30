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
    /// the clock and the relevant state, so a pool of transactions that die together is cleared without a full check of each.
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
        private readonly Bitcoin.Models.VBTCWithdrawalRequest.ProposalKeys _requestKeys = new();
        private readonly Dictionary<string, string?> _creations = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, (string? Refusal, SmartContractStateTrei.ProposalFields? Fields)> _references = new(StringComparer.Ordinal);

        /// <param name="height">The height of the block the proposal is for.</param>
        public ProposalPrecheck(long height, IEnumerable<Transaction>? pool = null) => (_height, _pool) = (height, pool);

        private readonly string _tip = CandidateFacts.TipNow();
        private readonly HashSet<string> _retired = new(StringComparer.Ordinal);
        private readonly HashSet<string> _notBurnable = new(StringComparer.Ordinal);

        private readonly Dictionary<string, ISet<string>> _registered = new(StringComparer.Ordinal);

        internal void CheckedRegistration(CandidateFacts facts, string? refusal)
        {
            if (facts.Registration is not ({ } reason, { Length: > 0 } key) || reason != refusal || _tip != CandidateFacts.TipNow()) return;
            if (!_registered.TryGetValue(reason, out var keys))
                _registered[reason] = keys = reason == TransactionValidatorService.ShopIdTaken
                    ? new SortedSet<string>(Comparer<string>.Create((a, b) => DbContext.DB_DecShopStateTrei.Collation.Compare(a, b)))
                    : new HashSet<string>(StringComparer.Ordinal);
            keys.Add(key);
        }

        internal string? RegistrationRefusal(CandidateFacts facts) =>
            facts.Registration is ({ } reason, { Length: > 0 } key) && _tip == CandidateFacts.TipNow()
            && _registered.TryGetValue(reason, out var keys) && keys.Contains(key) ? reason : null;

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
            {
                if (facts.FormRefusal != null || facts.Booking is not { } booking || _height < Globals.VaultMinimumPositionHeight
                    || _tip != CandidateFacts.TipNow() || !booking.Applies()) return facts.FormRefusal;
                return VaultDebitRefusal(booking.Uid, booking.Holder, booking.Amount, transfer: false, shield: false, booking: true);
            }
            if (facts.FormRefusal is { } tooLarge)
                return tooLarge; // a Recover() larger than a wallet writes one
            // Text written as a date that no date can hold: the full check refuses it in a mempool and a proposal at every height.
            if (facts.DateTextRefusal is { } dateText && !VerifiedXCore.Bitcoin.FROST.SignedRequestCarry.GoesBackAsMined(tx))
                return dateText;
            if (_tip != CandidateFacts.TipNow()) return null;
            if (LedgerIntegrityRules.ReserveBeingRecovered(tx, _height, _openRecovery, facts) is { } recovering)
                return recovering;
            if (facts.PoolRoots is { } roots && (RootChanged(roots.Asset, roots.Root) || RootChanged("VFX", roots.FeeRoot)))
                return "the shielded pool root has changed";
            AccountStateTrei? from = null;
            // The producer's own first check (signature, then balance) deletes one whose sender cannot pay what it spends. The
            // same row of the sender says too whether a reserve's send would leave less than the reserve must keep, which the
            // full check refuses for good.
            if (!PrivateTransactionTypes.IsZkAuthorizedPrivate(tx.TransactionType) && !string.IsNullOrEmpty(tx.FromAddress))
            {
                from = StateData.GetSpecificAccountStateTrei(tx.FromAddress);
                if ((from?.Balance ?? 0M) < tx.Amount + tx.Fee)
                    return "its sender's balance does not cover its amount and fee";
                if (tx.TransactionType is TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT or TransactionType.VBTC_V2_VALIDATOR_REGISTER
                    && (from?.Balance ?? 0M) < ValidatorService.ValidatorRequiredAmount())
                    return "its sender no longer holds the validator balance";
                // Use the same sender row and token spelling as the full transfer and burn checks.
                // Other transactions taken in this proposal must not change this balance.
                if (tx.TransactionType != TransactionType.VBTC_V2_CONTRACT_CREATE
                    && facts.Dispatched.Function is "TokenTransfer()" or "TokenBurn()")
                    foreach (var (key, amount) in facts.Debits)
                        if (key.Kind == SameBlockDebitGuard.LedgerKind.Token && key.Holder == tx.FromAddress
                            && key.ContractUid == facts.Dispatched.ContractUID
                            && (from?.TokenAccounts?.FirstOrDefault(t => t.SmartContractUID == key.ContractUid)?.Balance ?? 0M) < amount)
                            return "its sender's token balance does not cover the debit";
                if (from != null && ReserveFloorApplies(tx, facts) && TransactionValidatorService.ReserveFloorRefusal(tx, from.Balance) is { } belowTheFloor)
                    return belowTheFloor;
                if (from != null && tx.TransactionType == TransactionType.RESERVE && facts.Clock.Function == "CallBack()"
                    && TransactionValidatorService.CallBackCostRefusal(tx, from.Balance, null, null) != null) // the payment it brings back is read only where it decides
                {
                    var payment = facts.Clock.CallBackHash is { Length: > 0 } called ? ReserveTransactions.GetTransactions(called) : null;
                    if (TransactionValidatorService.CallBackCostRefusal(tx, from.Balance, null, payment) is { } costsTooMuch) return costsTooMuch;
                }
                // The sender became a validator since: what it sends may no longer touch the bonded stake.
                if (ValidatorBond.SpendRefusal(tx, _height, facts.Debits) is { } bonded)
                    return bonded;
                // (The full check asks a voter's balance except while this node downloads blocks.)
                if (tx.TransactionType == TransactionType.VOTE && facts.Dispatched.Function == "TopicVote()"
                    && (from?.Balance ?? 0M) - (tx.Amount + tx.Fee) < ValidatorService.ValidatorRequiredAmount()
                    && Globals.BlocksDownloadSlim.CurrentCount != 0 && Globals.BlocksDownloadV2Slim.CurrentCount != 0)
                    return "its sender no longer holds the balance a vote needs";
            }
            // Every rule of the full check that a transaction valid when it came can fail by waiting (ClockRules.Dying).
            if (ClockRules.ProducerRefusal(tx, facts.Clock, _height) is { } byTheClock)
                return byTheClock;
            // A creation of a contract the state already holds (another's, a burned one's, a watched vault's, one minted): the
            // full check refuses it before any code is read (LedgerIntegrityRules.CreationRefusedByState), read once a contract and sender.
            if (CreationRefused(tx, facts) is { } created)
                return created;
            // A contract it names in another spelling than the stored one (minted since it came): the full check refuses it for
            // good (LedgerIntegrityRules.ContractUids), with the same look-up of each id, one indexed row an id.
            if (NamesAContractInAnotherSpelling(tx, facts) is { } inexact)
                return inexact;
            if (facts.TokenEntry is { } entryToCredit && TokenEntryFull(entryToCredit.Address, entryToCredit.Uid, from))
                return "the recipient has no room for another token";
            if (ContractRefusal(tx, facts, from) is { } unavailable) return unavailable;
            if (StoredCodeRefusal(tx, facts) is { } byTheStoredCode) return byTheStoredCode;
            if (_height >= Globals.WithdrawalUniqueIdRulesHeight && facts.WithdrawalKey is { } request
                && _requestKeys.ReuseError(tx.FromAddress, request.Id, request.Vaults, tx.Hash, _height) is { } reused)
                return reused;
            if (facts.WithdrawalKey is { } pending && _height < Globals.VbtcWithdrawalConcurrencyHeight
                && EarlyWithdrawalBlocked(tx, facts, pending.Vaults))
                return "a withdrawal is already in progress or its requester is still in cooldown";
            // Nobody is debited for Bitcoin the key holders of a watched vault can no longer sign for (BtcWithdrawals.Refusal).
            if (facts.WithdrawalKey is { } drawn && facts.Dispatched.Function is "VBTCWithdrawalRequest()" or Bitcoin.Services.VBTCService.MultiWithdrawalFunction
                && BtcAttestRules.Recording(_height))
                foreach (var source in drawn.Vaults)
                    if (!string.IsNullOrEmpty(source) && Watched(source) && (_signing ??= new BtcVaultKeys.CannotSignAt(_height)).Refusal(source) is { } cannotSign)
                        return cannotSign;
            // A reserve has one vBTC transfer of a vault on its way at a time; another was mined since this one came.
            if (tx.TransactionType == TransactionType.VBTC_V2_TRANSFER && tx.FromAddress?.StartsWith("xRBX") == true
                && facts.Dispatched is (not Bitcoin.Services.VBTCService.MultiTransferFunction, { Length: > 0 } sent)
                && TransfersOnTheirWay(tx.FromAddress).Any(x => x.Uid == sent && x.Hash != tx.Hash))
                return "a transfer of the reserve from this vault is already on its way";
            if (facts.Completion is { Vault: { Length: > 0 } vault, Hash: { Length: > 0 } hash })
            {
                // A missing row still goes through verification, which also reports the store gap.
                var row = Bitcoin.Models.VBTCWithdrawalRequest.GetByTransactionHash(hash, vault);
                if (row != null && (row.IsCompleted || _height >= Globals.PathAuditRulesHeight && row.RequestorAddress != tx.FromAddress))
                    return "the request is complete or belongs to another sender";
            }
            if (tx.TransactionType == TransactionType.VBTC_V2_BRIDGE_LOCK && facts.Dispatched is ("VBTCBridgeLock()", { } uid)
                && _references.TryGetValue(uid, out var entry) && entry.Fields?.Uid == uid)
            {
                if (facts.LockId != null && Bitcoin.Models.VBTCBridgeLockState.GetByLockId(facts.LockId) != null)
                    return "the lock is already recorded";
                _signing ??= new BtcVaultKeys.CannotSignAt(_height);
                if (!_lockRefusals.TryGetValue(uid, out var reason))
                    _lockRefusals[uid] = reason = _signing.Refusal(uid) ?? BtcVaultKeys.BridgeLockKeyRefusal(uid, _height);
                if (reason != null) return reason;
            }
            if (CreditRefused(tx, facts)) return "the vault has no room for another holder";
            if (VaultDebitRefusal(tx, facts) is { } debit) return debit;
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

        /// <summary>Ordinary rows stop here. Transfers and withdrawals check their own bounded set of inputs.</summary>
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
            var limit = tx.TransactionType switch
            {
                TransactionType.VBTC_V2_WITHDRAWAL_REQUEST => Bitcoin.Services.VBTCService.MaxMultiWithdrawalInputs,
                TransactionType.VBTC_V2_TRANSFER => Bitcoin.Services.VBTCService.MaxMultiTransferInputs,
                _ => MostNamedIdsAsked
            };
            var asked = 0;
            foreach (var uid in facts.NamedUids)
            {
                if (uid == created) continue;
                if (asked++ == limit) return null;
                if (!_references.TryGetValue(uid, out var reference))
                {
                    var fields = SmartContractStateTrei.ProposalReference(uid);
                    _references[uid] = reference = (LedgerIntegrityRules.ReferenceSpelling(uid, fields?.Uid), fields);
                }
                if (reference.Refusal != null) return reference.Refusal;
            }
            return null;
        }

        private string? VaultDebitRefusal(Transaction tx, CandidateFacts facts)
        {
            if (facts.OverContractsNamed || !VaultLedgerStore.IsHolder(tx.FromAddress)) return null;
            var shield = tx.TransactionType == TransactionType.VBTC_V2_SHIELD;
            var withdrawal = tx.TransactionType == TransactionType.VBTC_V2_WITHDRAWAL_REQUEST;
            if (withdrawal && facts.Dispatched.Function is not ("VBTCWithdrawalRequest()" or Bitcoin.Services.VBTCService.MultiWithdrawalFunction))
                return null;
            if (!withdrawal && !shield && tx.TransactionType != TransactionType.VBTC_V2_BRIDGE_LOCK && !facts.IsVaultTransfer)
                return null;
            var limit = withdrawal ? Bitcoin.Services.VBTCService.MaxMultiWithdrawalInputs : Bitcoin.Services.VBTCService.MaxMultiTransferInputs;
            var inputs = 0;
            // A single call can name several vaults. The guard sums only this transaction's entries for each ledger key here.
            foreach (var group in facts.Debits.Where(d => d.Key.Kind == SameBlockDebitGuard.LedgerKind.VbtcV2
                && d.Key.Holder == tx.FromAddress).GroupBy(d => d.Key))
            {
                if (++inputs > limit) return null;
                if (VaultDebitRefusal(group.Key.ContractUid, tx.FromAddress, group.Sum(d => d.Amount), facts.IsVaultTransfer, shield, false) is { } why)
                    return why;
            }
            return null;
        }

        private string? VaultDebitRefusal(string uid, string holder, decimal amount, bool transfer, bool shield, bool booking)
        {
            if (!VaultLedgerStore.IsHolder(holder) || amount <= 0M) return null;
            if ((shield || booking) && !_references.ContainsKey(uid))
            {
                var fields = SmartContractStateTrei.ProposalReference(uid);
                _references[uid] = (LedgerIntegrityRules.ReferenceSpelling(uid, fields?.Uid), fields);
            }
            if (!_references.TryGetValue(uid, out var reference) || reference.Refusal != null
                || reference.Fields is not { } vault || vault.Uid != uid || string.IsNullOrEmpty(vault.Owner)) return null;

            // A watched owner's transfer has a minimum, but no minimum remainder. No deposit balance is needed.
            var owner = vault.Owner == holder;
            decimal? balance = null;
            if (!owner)
            {
                balance = vault.Moved
                    ? VaultLedgerStore.Entries().FindById(VaultLedgerStore.EntryId(uid, holder))?.Balance ?? 0M
                    : EmbeddedBalance(uid, holder, false);
                // The shield's transparent balance can use a local owner and counts a row naming both sides twice.
                // The block's position rule always uses the committed ledger balance.
                if (!booking && (!shield || Bitcoin.Models.VBTCContractV2.GetContract(uid)?.OwnerAddress != holder)
                    && (shield && !vault.Moved ? EmbeddedBalance(uid, holder, true) : balance) < amount)
                    return "its sender's vBTC balance does not cover the debit";
            }
            if (_height < Globals.VaultMinimumPositionHeight || !Watched(uid)) return null;
            if (!owner && holder.StartsWith("xRBX"))
                balance -= ReserveTransactions.TotalOf(TransfersOnTheirWay(holder), uid);
            return BtcVaultLedger.WatchedPositionRefusal(uid, vault.Owner, holder, balance, amount, transfer);
        }

        private readonly Dictionary<string, bool> _inProgress = new(StringComparer.Ordinal);

        private bool EarlyWithdrawalBlocked(Transaction tx, CandidateFacts facts, string[] vaults)
        {
            // Earlier blocks can read a local-only request or use a different gate for
            // a multi-input request. Leave both cases to verification.
            var gate = Bitcoin.Services.VBTCService.WithdrawalGateHeight(_height);
            if (gate < Globals.V2WithdrawalExpiryFixHeight || (facts.Dispatched.Function != "VBTCWithdrawalRequest()"
                && (facts.Dispatched.Function != Bitcoin.Services.VBTCService.MultiWithdrawalFunction || gate != _height))) return false;
            foreach (var requested in vaults)
            {
                if (string.IsNullOrEmpty(requested)) continue;
                if (!_inProgress.TryGetValue(requested, out var active))
                    _inProgress[requested] = active = Bitcoin.Models.VBTCWithdrawalRequest.HasActiveContractRequest(requested, gate, includeLocalOnlyRows: false);
                if (active || Bitcoin.Models.VBTCWithdrawalRequest.IsRequestorInRepeatCooldown(tx.FromAddress, requested, gate)) return true;
            }
            return false;
        }

        private BtcVaultKeys.CannotSignAt? _signing;
        private readonly Dictionary<string, string?> _lockRefusals = new(StringComparer.Ordinal);
        private readonly IEnumerable<Transaction>? _pool;
        private Dictionary<string, HashSet<string>>? _asked;
        private readonly Dictionary<string, VaultLedgerStore.ProposalLedger?> _balances = new(StringComparer.Ordinal);

        private Dictionary<string, HashSet<string>> AskedBalances()
        {
            var asked = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            if (_pool == null) return asked;
            // Only already prepared facts. Never parse the waiting pool to answer one question.
            foreach (var tx in _pool)
            {
                if (CandidateFacts.Known(tx) is not { } facts) continue;
                foreach (var (uid, recipient) in facts.Credits)
                {
                    if (string.IsNullOrEmpty(uid) || string.IsNullOrEmpty(recipient)) continue;
                    if (!asked.TryGetValue(uid, out var recipients)) asked[uid] = recipients = new(StringComparer.Ordinal);
                    recipients.Add(recipient);
                }
                if (facts.Booking is { } booking)
                {
                    if (!asked.TryGetValue(booking.Uid, out var requesters)) asked[booking.Uid] = requesters = new(StringComparer.Ordinal);
                    requesters.Add(booking.Holder);
                }
                foreach (var (key, _) in facts.Debits)
                {
                    if (key.Kind != SameBlockDebitGuard.LedgerKind.VbtcV2 || key.Holder != tx.FromAddress) continue;
                    if (!asked.TryGetValue(key.ContractUid, out var holders))
                        asked[key.ContractUid] = holders = new(StringComparer.Ordinal);
                    holders.Add(tx.FromAddress);
                }
            }
            return asked;
        }

        private readonly Dictionary<string, bool> _watched = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _holderCounts = new(StringComparer.Ordinal);

        private bool Watched(string uid)
        {
            if (!_watched.TryGetValue(uid, out var watched)) _watched[uid] = watched = BtcAttestBalance.IsAttestedVault(uid);
            return watched;
        }

        private bool CreditRefused(Transaction tx, CandidateFacts facts)
        {
            foreach (var (uid, recipient) in facts.Credits)
            {
                if (string.IsNullOrEmpty(uid) || string.IsNullOrEmpty(recipient)
                    || !_references.TryGetValue(uid, out var reference) || reference.Fields is not { } vault || vault.Uid != uid
                    || vault.Owner == recipient || !Watched(uid)) continue;
                if (!vault.Moved)
                {
                    var ledger = EmbeddedLedger(uid, recipient, tx.FromAddress);
                    if (ledger != null && ledger.Holders >= BtcVaultLedger.HolderLimit
                        && ledger.Balances.TryGetValue(recipient, out var holder) && !holder.Named) return true;
                    continue;
                }
                // A moved ledger counts open claims at zero. Use its normal stored-row readers.
                var header = new SmartContractStateTrei { SmartContractUID = uid, LedgerMoved = true, LedgerHolders = vault.Holders };
                if (!_holderCounts.TryGetValue(uid, out var count))
                    _holderCounts[uid] = count = VaultLedgerStore.HolderCount(header);
                if (count >= BtcVaultLedger.HolderLimit && !VaultLedgerStore.Names(header, recipient)) return true;
            }
            return false;
        }

        private VaultLedgerStore.ProposalLedger? EmbeddedLedger(string uid, string holder, string? sender = null)
        {
            if (_balances.TryGetValue(uid, out var ledger)) return ledger;
            _balances[uid] = null; // a failed read or sum leaves this vault to the full check
            _asked ??= AskedBalances();
            if (!_asked.Remove(uid, out var holders)) holders = new(StringComparer.Ordinal);
            holders.Add(holder);
            if (!string.IsNullOrEmpty(sender)) holders.Add(sender);
            return _balances[uid] = VaultLedgerStore.ProposalBalances(uid, _references[uid].Fields!.Owner, holders, Watched(uid));
        }

        private decimal? EmbeddedBalance(string uid, string sender, bool shield)
        {
            var ledger = EmbeddedLedger(uid, sender);
            if (ledger == null || !ledger.Balances.TryGetValue(sender, out var balance)) return null;
            return shield ? balance.Received + balance.Sent : balance.Balance;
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

        // A controller can change while an already admitted row is in the pool. Read the same
        // oldest contract as VerifyTX and keep only the fields the proposal can decide from.
        private readonly Dictionary<string, string?> _poolRoots = new(StringComparer.Ordinal);

        private bool RootChanged(string asset, string? supplied)
        {
            if (string.IsNullOrWhiteSpace(supplied)) return false;
            if (!_poolRoots.TryGetValue(asset, out var current))
            {
                // A missing or unreadable root leaves the full check in charge for this asset until the next proposal.
                try { current = ShieldedPoolService.GetCurrentMerkleRootB64(asset)?.Trim(); }
                catch (Exception ex)
                {
                    ErrorLogUtility.LogError($"Pool root unavailable during proposal: {ex.Message}", "ProposalPrecheck.RootChanged");
                    current = null;
                }
                _poolRoots[asset] = current;
            }
            return current != null && !string.Equals(current, supplied.Trim(), StringComparison.Ordinal);
        }

        private readonly Func<string?, ReserveRecovery?> _openRecovery = ReserveRecovery.OpenByReserve();
        // An account with room needs no list. A full one can still receive a token it already holds.
        private readonly Dictionary<string, HashSet<string>?> _fullTokenAccounts = new(StringComparer.Ordinal);

        private bool TokenEntryFull(string address, string uid, AccountStateTrei? from)
        {
            if (!_fullTokenAccounts.TryGetValue(address, out var held))
            {
                var accounts = (from?.Key == address ? from : StateData.GetSpecificAccountStateTrei(address))?.TokenAccounts;
                _fullTokenAccounts[address] = held = LedgerIntegrityRules.TokenAccountsHaveRoom(accounts, _height)
                    ? null : accounts!.Select(x => x.SmartContractUID).ToHashSet(StringComparer.Ordinal);
            }
            return held != null && !held.Contains(uid);
        }

        private sealed record TokenState(Models.SmartContracts.TokenDetails Details, HashSet<string>? Banned);
        private readonly Dictionary<string, TokenState?> _tokens = new(StringComparer.Ordinal);
        private readonly Dictionary<string, (HashSet<string> Used, int Purchases, List<string> Cancelled)> _purchaseKeys = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string?> _codes = new(StringComparer.Ordinal);
        private readonly Dictionary<string, List<(string Hash, string? Uid, decimal Amount)>> _onTheirWay = new(StringComparer.Ordinal);

        /// <summary>The reserve's vBTC transfers that have not settled, read once a proposal however many more of its transfers wait.</summary>
        private List<(string Hash, string? Uid, decimal Amount)> TransfersOnTheirWay(string reserve)
        {
            if (!_onTheirWay.TryGetValue(reserve, out var transfers)) _onTheirWay[reserve] = transfers = ReserveTransactions.PendingVBTCTransfers(reserve);
            return transfers;
        }

        /// <summary>
        /// Why the full check refuses <paramref name="tx"/> for the stored code of the contract it names, where an earlier read of that code
        /// tells: an evolution of a contract that has no Evolving feature, or reads that fit no block any more. An owner can replace the code
        /// while calls that name it wait. Nothing is run to ask: the code's digest is read once a proposal for each contract.
        /// </summary>
        private string? StoredCodeRefusal(Transaction tx, CandidateFacts facts)
        {
            if (facts.RuleCall is not (var function, { Length: > 0 } uid)) return null;
            if (!_codes.TryGetValue(uid, out var code)) _codes[uid] = code = LedgerIntegrityRules.StoredCode(uid);
            if (code == null) return null; // no such contract: its function's own rule tells
            return LedgerIntegrityRules.KnownEvolutionRefusal(tx, function, code, _height)
                ?? (VerifiedXCore.Trillium.ContractAdmissionReads.CarriedUnitsOf(tx.Hash, _height) is { } carried
                    ? LedgerIntegrityRules.KnownReadRefusal(tx, function, uid, code, carried, _height) : null);
        }

        private string? ContractRefusal(Transaction tx, CandidateFacts facts, AccountStateTrei? from)
        {
            var (function, uid) = facts.Dispatched;
            if (function == null || string.IsNullOrEmpty(uid) || !_references.TryGetValue(uid, out var named)
                || named.Refusal != null) return null;
            var state = named.Fields;

            if (tx.TransactionType == TransactionType.NFT_SALE)
            {
                var start = function is "Sale_Start()" or "M_Sale_Start()";
                var finish = function is "Sale_Complete()" or "M_Sale_Complete()";
                if (!start && !finish && function != "Sale_Cancel()") return null;
                if (state == null) return !finish || _height >= Globals.SaleCompleteContractRulesHeight ? "SC does not exist." : null;
                if (state.IsToken || (finish ? state.NextOwner : state.Owner) != tx.FromAddress
                    || (start ? state.Locked || state.NextOwner != null : !state.Locked || state.NextOwner == null))
                    return "the sale no longer agrees with the contract";
                if (finish && from != null && facts.Sale.Payments is { } payments && tx.Amount + tx.Fee + payments > from.Balance)
                    return "the buyer no longer covers the sale payments";
                if (facts.Sale.Key is { } key)
                {
                    if (finish && _height >= Globals.SaleListingKeyHeight && state.SaleKey != null && state.SaleKey != key)
                        return "the sale has a different purchase key";
                    if (!_purchaseKeys.TryGetValue(uid, out var history))
                    {
                        var row = SmartContractStateTrei.GetSCST().Query().Where(x => x.SmartContractUID == uid)
                            .OrderBy(x => x.Id).Select(x => new { x.PurchaseKeys, x.CancelledSaleBuyers }).FirstOrDefault();
                        _purchaseKeys[uid] = history = (new HashSet<string>(row?.PurchaseKeys ?? new(), StringComparer.Ordinal),
                            row?.PurchaseKeys?.Count ?? 0, row?.CancelledSaleBuyers ?? new());
                    }
                    if (history.Used.Contains(key)) return "the purchase key was already used";
                    if (start && _height >= Globals.SaleListingKeyHeight && facts.Sale.Buyer is { } buyer && history.Cancelled.Contains(buyer))
                        return "an earlier sale of the contract to this buyer was cancelled";
                    if (start && history.Purchases >= BtcVaultLedger.MaxPurchaseKeys && (_height >= Globals.NftPurchaseKeyCapHeight || Watched(uid)))
                        return "the contract has no room for another purchase key";
                    if (start && _height >= Globals.SaleBuyerCapHeight && history.Cancelled.Count >= BtcVaultLedger.MaxCancelledSaleBuyers && Watched(uid))
                        return "the vault has no room for another cancelled buyer";
                }
                return null;
            }
            if (!LedgerIntegrityRules.ContractFunctionTypes.Contains(tx.TransactionType)
                || tx.TransactionType == TransactionType.VBTC_V2_CONTRACT_CREATE) return null;
            switch (function)
            {
                case "Update()":
                case "Transfer()":
                case "Burn()":
                    if (state == null) return "SC does not exist.";
                    if (state.Owner != tx.FromAddress || state.Locked || (function != "Burn()" && state.NextOwner != null)
                        || (function != "Update()" && state.IsToken))
                        return "the contract is no longer available to its sender";
                    return null;
                case "Evolve()":
                case "Devolve()":
                case "ChangeEvolveStateSpecific()":
                    // VerifyTX checks a specific state change at every height in a proposal.
                    if (state == null)
                        return function == "ChangeEvolveStateSpecific()" || _height >= Globals.SaleCompleteContractRulesHeight
                            ? "SC does not exist." : null;
                    return state.Locked || state.Minter != tx.FromAddress || state.Owner != tx.ToAddress
                        ? "the change no longer names the minter and owner of an unlocked contract" : null;
            }
            if (state == null || (!PausedRefused.Contains(function) && function != "TokenPause()")) return null;
            if (!_tokens.TryGetValue(uid, out var token))
            {
                var details = SmartContractStateTrei.ProposalToken(uid);
                _tokens[uid] = token = details == null ? null : new TokenState(details, details.AddressBlackList?.ToHashSet(StringComparer.Ordinal));
            }
            if (token == null) return "the contract has no token details";
            var t = token.Details;
            if (t.IsPaused && function != "TokenPause()" && (function != "TokenMint()" || _height >= Globals.TokenMintRulesHeight))
                return "its token contract is paused";
            if (function is "TokenPause()" or "TokenMint()" or "TokenContractOwnerChange()" or "TokenBanAddress()" or "TokenVoteTopicCreate()"
                && t.ContractOwner != tx.FromAddress)
                return "only the current token owner can make this call";
            if (function == "TokenContractOwnerChange()" && (state.Locked || state.NextOwner != null)) return "the contract is changing hands";
            if (function == "TokenVoteTopicCreate()" && !t.TokenVoting) return "the token has no voting";
            if (function is "TokenTransfer()" or "TokenVoteTopicCast()" && token.Banned?.Contains(tx.FromAddress) == true)
                return "the token bars its sender";
            if (function == "TokenTransfer()" && state.KeyRevealed) return "the token key is revealed";
            if (function == "TokenBurn()" && !t.TokenBurnable) return "burning is disabled";
            if (function is "TokenTransfer()" or "TokenBurn()")
            {
                foreach (var (key, amount) in facts.Debits)
                    if (key.Kind == SameBlockDebitGuard.LedgerKind.Token && key.Holder == tx.FromAddress && key.ContractUid == uid
                        && BitConverter.GetBytes(decimal.GetBits(amount)[3])[2] > t.DecimalPlaces) return "too many token decimal places";
            }
            if (function == "TokenMint()")
            {
                if (t.StartingSupply > 0M || !t.TokenMintable) return "minting is disabled";
                if (facts.MintAmount is { } amount)
                    return LedgerIntegrityRules.TokenMintRefusal(t, amount, from?.TokenAccounts?.FirstOrDefault(x => x.SmartContractUID == uid)?.Balance ?? 0M, _height);
            }
            if (function == "TokenVoteTopicCast()" && facts.Topic is { } topic)
            {
                var vote = t.TokenTopicList?.FirstOrDefault(x => x.TopicUID == topic);
                var account = from?.TokenAccounts?.FirstOrDefault(x => x.SmartContractUID == uid);
                if (vote == null || account == null || account.Balance < vote.MinimumVoteRequirement) return "the holder cannot vote on this topic";
                if (TokenVote.CheckSpecificAddressTokenVoteOnTopic(tx.FromAddress, topic)) return "the holder already voted on this topic";
            }
            return null;
        }
    }
}
