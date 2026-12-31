using NBitcoin.Protocol;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Arbiter;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Models.DST;
using VerifiedXCore.Models.SmartContracts;
using VerifiedXCore.P2P;
using VerifiedXCore.Privacy;
using VerifiedXCore.Utilities;
using Spectre.Console;
using System;
using System.Linq;
using System.Net;
using System.Security.Principal;
using System.Xml.Linq;

namespace VerifiedXCore.Services
{
    public class TransactionValidatorService
    {
        /// <summary>Rejection reason returned when a TX hash is already present in the
        /// <see cref="Globals.MemBlocks"/> replay guard. Shared so callers can recognise it
        /// as a replay-guard result rather than a state-trie problem.</summary>
        public const string TX_ALREADY_SENT_REASON = "This transactions has already been sent.";

        /// <summary>
        /// The start of the refusal of a transaction whose data a rule could not read (a throw caused by what it says, see
        /// <see cref="StateData.IsTransactionDataFault"/>). The same on every node, so a block carrying it is refused for its
        /// own contents; not a sign of this node's state being wrong.
        /// </summary>
        public const string UnreadableDataPrefix = "The transaction's data could not be read: ";

        /// <summary>
        /// From <see cref="Globals.CsReportV3RulesHeight"/>: why a registration's or heartbeat's IsS3C is refused (present
        /// and neither a JSON boolean nor null), or null. Read as a typed boolean, an integer past its range threw.
        /// </summary>
        internal static string? DeclaredS3CRefusal(JObject data, long height)
        {
            if (height < Globals.CsReportV3RulesHeight) return null;
            var flag = data["IsS3C"];
            if (flag == null || flag.Type == JTokenType.Null || flag.Type == JTokenType.Boolean) return null;
            return "IsS3C must be true, false or absent.";
        }

        /// <summary>From <see cref="Globals.CsReportV3RulesHeight"/>: the fewest blocks between one sender's registrations and heartbeats.</summary>
        public const long ValidatorTxMinBlocks = 100;

        /// <summary>
        /// From <see cref="Globals.CsReportV3RulesHeight"/>: why a registration or heartbeat judged for the block at
        /// <paramref name="height"/> is refused because its sender sent one in the <see cref="ValidatorTxMinBlocks"/> - 1 blocks
        /// before it, or null. Both are free, and each one mined rewrote the epoch's signer-set row and was parsed again by
        /// every scan of the window, so one address could fill blocks with them. Read from the committed blocks below the
        /// height (the registry's kept window), not from a seat's sign of life, which finality votes raise too. A sender's
        /// second in one block is refused by the block's own rule (LedgerIntegrityRules.RegisterNftStepInBlock). An exit is
        /// never limited.
        /// </summary>
        internal static string? ValidatorTxRateRefusal(Transaction tx, long height, ProposalReceipts? proposal = null)
        {
            if (height < Globals.CsReportV3RulesHeight || string.IsNullOrEmpty(tx.FromAddress)) return null;
            if (tx.TransactionType != TransactionType.VBTC_V2_VALIDATOR_REGISTER && tx.TransactionType != TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT) return null;
            if (height - 1 < 0 || ValidatorTxMinBlocks < 2) return null;
            IEnumerable<(long Height, Transaction Tx)> Recent() =>
                VBTCValidatorRegistry.ValidatorTxsWithin(height - 1, (int)(ValidatorTxMinBlocks - 2))
                    .Where(x => x.Tx.TransactionType is TransactionType.VBTC_V2_VALIDATOR_REGISTER or TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT);

            long? last;
            if (proposal != null && Globals.LastBlock is { Hash: { Length: > 0 } hash } parent && parent.Height == height - 1)
            {
                if (proposal.ValidatorWindow is not { } window || window.Height != parent.Height || window.Hash != hash)
                {
                    // Oldest first, so the last entry for an address wins just as in the ordinary check.
                    var latest = new Dictionary<string, long>(StringComparer.Ordinal);
                    foreach (var (block, row) in Recent())
                        if (!string.IsNullOrEmpty(row.FromAddress)) latest[row.FromAddress] = block;
                    window = (parent.Height, hash, latest);
                    proposal.ValidatorWindow = window;
                }
                last = window.Latest.TryGetValue(tx.FromAddress, out var seen) ? seen : null;
            }
            else
                last = Recent().Where(x => string.Equals(x.Tx.FromAddress, tx.FromAddress, StringComparison.Ordinal))
                    .Select(x => (long?)x.Height).LastOrDefault();
            return last is long at
                ? $"A validator sends one registration or heartbeat every {ValidatorTxMinBlocks} blocks; {tx.FromAddress} sent one at block {at}."
                : null;
        }

        /// <summary>The start of the refusal of a transaction whose nonce is not the one its sender's state expects (TXHeightRule4).</summary>
        public const string InvalidNonceReason = "Invalid transaction nonce";

        /// <summary>
        /// Why a reserve account's transaction would take its balance below the 0.5 VFX it must keep, or null: the rule of the
        /// full check for a reserve's send (not its Register(), CallBack() or Recover()), which the block producer's precheck asks
        /// too (Data.ProposalPrecheck), so the two cannot differ.
        /// </summary>
        internal static string? ReserveFloorRefusal(Transaction tx, decimal balance) => balance - (tx.Fee + tx.Amount) < 0.5M
            ? "This transaction will make the balance too low. Must maintain a balance above 0.5 VFX with a Reserve Account." : null;

        /// <summary>The most a reserve's CallBack() costs, and the least it leaves: many times the fee of the largest Recover().</summary>
        internal const decimal CallBackRest = 0.01M;

        /// <summary>
        /// Why a reserve account's CallBack() costs too much or leaves its reserve too little, or null. It may go below the 0.5 VFX
        /// the reserve's sends must leave (<see cref="ReserveFloorRefusal"/>), but not so far that the reserve could no longer pay for a
        /// Recover(). What it brings back to the balance counts (<paramref name="payment"/>), so that a reserve with little left can still take back a large payment. Several transactions of one reserve in a block leave the 0.5 VFX between them (SameBlockDebitGuard.CommittedBalance).
        /// In a block from Globals.CallBackCostHeight; a mempool and a proposal (<paramref name="blockHeight"/> null) at every height, and
        /// the block producer's precheck asks it too (Data.ProposalPrecheck).
        /// </summary>
        /// <param name="payment">The payment it calls back; null when it names none.</param>
        internal static string? CallBackCostRefusal(Transaction tx, decimal balance, long? blockHeight, ReserveTransactions? payment) =>
            blockHeight < Globals.CallBackCostHeight ? null
            : tx.Fee > CallBackRest ? $"A CallBack() pays a fee of at most {CallBackRest} VFX."
            : balance - (tx.Fee + tx.Amount) + (payment?.TransactionType == TransactionType.TX ? payment.Amount : 0M) < CallBackRest ? $"A CallBack() leaves its Reserve Account at least {CallBackRest} VFX, for a Recover()."
            : null;

        /// <summary>Why a transaction from an address with no account is refused.</summary>
        public const string NewAccountNoBalanceReason = "This is a new account with no balance, or your wallet does not have all the blocks in the chain.";

        /// <summary>Whether a failure reason is that nonce refusal: the sender's state moved, and a transaction built again can pass.</summary>
        public static bool IsNonceRefusal(string? reason) => reason != null && reason.Contains(InvalidNonceReason, StringComparison.Ordinal);

        /// <summary>
        /// Consensus validation for a vBTC V2 multi-contract withdrawal request
        /// (Function "VBTCWithdrawalRequestMultiV2()"). Semantics are exactly those of N single
        /// withdrawal requests: per-contract existence, the fee floor (from VbtcWithdrawalConcurrencyHeight;
        /// before it, the per-contract active-request gate and the per-requestor repeat cooldown) and the
        /// identical owner/non-owner balance formula — the only thing shared across inputs is the
        /// requester, the destination and the fee rate.
        /// </summary>
        private static async Task<(bool Ok, string Reason)> ValidateVbtcV2MultiWithdrawalRequest(
            Transaction txRequest, JObject jobj, long? blockHeight, bool blockDownloads, bool blockVerify)
        {
            var requesterAddress = txRequest.FromAddress;

            // Reserve-held vBTC is locked: its only exit is a V2 transfer back to a normal VFX
            // address — same rule as the single shape.
            if (requesterAddress.StartsWith("xRBX"))
                return (false, "Reserve accounts cannot request BTC withdrawals. Move the vBTC to a normal VFX address first.");

            // Hybrid hygiene: post-gate a multi TX must not also carry the single shape, so it can
            // never be interpreted two ways.
            if (jobj["ContractUID"] != null)
                return (false, "Multi-contract vBTC withdrawal must not contain a top-level ContractUID.");
            if (jobj["Amount"] != null)
                return (false, "Multi-contract vBTC withdrawal must not contain a top-level Amount; use TotalAmount and Inputs.");

            var btcAddress = jobj["BTCAddress"]?.ToObject<string>();
            var feeRate = jobj["FeeRate"]?.ToObject<int?>();
            var totalAmount = jobj["TotalAmount"]?.ToObject<decimal?>();
            var inputs = jobj["Inputs"]?.ToObject<List<VBTCV2MultiWithdrawalInput>>();

            if (string.IsNullOrEmpty(btcAddress) || !feeRate.HasValue)
                return (false, "Missing required fields for multi-contract vBTC withdrawal (BTCAddress, FeeRate).");

            if (feeRate.Value <= 0)
                return (false, "FeeRate must be greater than zero for multi-contract vBTC withdrawal.");

            // VbtcWithdrawalConcurrencyHeight: the contract lock and the repeat cooldown stop applying (escrow and the
            // same-block debit guard bound what one holder can have open), and every input - its own Bitcoin
            // transaction - must clear the fee floor.
            var concurrencyActive = Bitcoin.Services.VBTCService.WithdrawalConcurrencyActive(blockHeight ?? ((Globals.LastBlock?.Height ?? 0) + 1));

            if (inputs == null || !inputs.Any())
                return (false, "Inputs cannot be empty for multi-contract vBTC withdrawal.");

            if (inputs.Count > Bitcoin.Services.VBTCService.MaxMultiWithdrawalInputs)
                return (false, $"Multi-contract vBTC withdrawal exceeds the maximum of {Bitcoin.Services.VBTCService.MaxMultiWithdrawalInputs} inputs.");

            // Duplicate SCUIDs would let each input pass an individual balance check while jointly
            // overspending the contract — and would mint two rows the per-contract gate can't tell
            // apart.
            if (LedgerIntegrityRules.HasDuplicateContract(inputs.Select(x => x.SCUID)))
                return (false, "Multi-contract vBTC withdrawal inputs must reference distinct contracts.");

            decimal inputSum = 0M;
            foreach (var input in inputs)
            {
                if (string.IsNullOrEmpty(input.SCUID))
                    return (false, "Input SCUID cannot be null for multi-contract vBTC withdrawal.");
                if (input.Amount <= 0)
                    return (false, "Input amounts must be greater than zero for multi-contract vBTC withdrawal.");
                if (input.Amount != Math.Round(input.Amount, 8))
                    return (false, "Input amounts cannot have more than 8 decimal places for multi-contract vBTC withdrawal.");
                if (concurrencyActive)
                {
                    var floorError = Bitcoin.Services.VBTCService.GetWithdrawalFeeFloorError(input.Amount, feeRate.Value, $"Multi-contract vBTC withdrawal input {input.SCUID}");
                    if (floorError != null)
                        return (false, floorError);
                }
                inputSum += input.Amount;
            }

            if (!totalAmount.HasValue || totalAmount.Value != inputSum)
                return (false, "TotalAmount must equal the sum of input amounts for multi-contract vBTC withdrawal.");

            var gateHeight = blockHeight ?? Bitcoin.Services.VBTCService.WithdrawalGateHeight(null);

            // Per-CONTRACT mempool guard (same-block defense), MEMPOOL ADMISSION ONLY: mempool
            // contents are per-node, so a node still holding a losing duplicate must never reject a
            // block its peers accepted. Determinism post-mine comes from HasActiveContractRequest.
            HashSet<string> pendingContracts = new HashSet<string>(StringComparer.Ordinal);
            if (!blockVerify && !blockDownloads && !concurrencyActive)
            {
                var mempool = TransactionData.GetPool();
                var pendingWithdrawals = mempool.Query().Where(x =>
                    x.TransactionType == TransactionType.VBTC_V2_WITHDRAWAL_REQUEST &&
                    x.Hash != txRequest.Hash
                ).ToList();

                foreach (var existingTx in pendingWithdrawals)
                {
                    foreach (var (pendingScUid, _) in Bitcoin.Services.VBTCService.GetVbtcV2WithdrawalOutflows(existingTx))
                        pendingContracts.Add(pendingScUid);
                }
            }

            foreach (var input in inputs)
            {
                var scState = SmartContractStateTrei.GetSmartContractState(input.SCUID);
                if (scState == null)
                    return (false, $"vBTC V2 contract not found in state trei: {input.SCUID}");

                // Fund-loss audit item 6: one row per input shares the request's UniqueId; none may reuse a mined key.
                if ((blockHeight ?? ((Globals.LastBlock?.Height ?? 0) + 1)) >= Globals.WithdrawalUniqueIdRulesHeight)
                {
                    var wdUniqueId = jobj["UniqueId"]?.ToObject<string?>() ?? txRequest.Hash;
                    var reuseError = VBTCWithdrawalRequest.UniqueIdReuseError(requesterAddress, wdUniqueId, input.SCUID, txRequest.Hash, blockHeight);
                    if (reuseError != null)
                        return (false, reuseError);
                }

                // VX-01: same contract-type rule as the single shape.
                if (!Bitcoin.Services.VBTCService.IsVbtcV2Contract(scState))
                    return (false, $"Contract {input.SCUID} is not a vBTC V2 contract.");

                if (!concurrencyActive)
                {
                    // S3C §0: per-CONTRACT active-withdrawal gate. includeLocalOnlyRows: false —
                    // consensus must not read rows that exist on this node only (fork vector).
                    if (VBTCWithdrawalRequest.HasActiveContractRequest(input.SCUID, gateHeight, includeLocalOnlyRows: false))
                        return (false, $"A withdrawal is already in progress for contract {input.SCUID}; try again once it completes.");

                    if (VBTCWithdrawalRequest.IsRequestorInRepeatCooldown(requesterAddress, input.SCUID, gateHeight))
                        return (false, $"Requestor {requesterAddress} has a recently expired incomplete withdrawal on contract {input.SCUID} and is in the repeat-request cooldown ({VBTCWithdrawalRequest.REPEAT_REQUEST_COOLDOWN_BLOCKS} blocks).");

                    if (pendingContracts.Contains(input.SCUID))
                        return (false, $"A withdrawal request for contract {input.SCUID} is already pending in the mempool.");
                }

                // Balance: identical formula to the single shape, per input contract.
                bool isRequesterOwner = requesterAddress == scState.OwnerAddress;
                decimal ledgerBalance = 0M;

                ledgerBalance = VerifiedXCore.Bitcoin.Attestation.VaultLedgerStore.Balance(scState, requesterAddress);

                decimal totalBalance = ledgerBalance;
                var deposit = new OwnerDepositCheck(OwnerDepositStatus.NotQueried, 0M);
                if (isRequesterOwner)
                {
                    ledgerBalance = Bitcoin.Services.VBTCService.GetOwnerLedgerBalance(scState, requesterAddress, blockHeight ?? Bitcoin.Services.VBTCService.NextBlockHeight);

                    deposit = await VbtcOwnerDeposit.CheckAsync(() => Bitcoin.Services.VBTCService.ResolveDepositAddress(scState, null),
                        input.Amount - ledgerBalance, blockDownloads, blockVerify, scState.SmartContractUID, blockHeight ?? Bitcoin.Services.VBTCService.NextBlockHeight); // fund-loss audit item 8
                    if (deposit.Status == OwnerDepositStatus.Unverifiable)
                        return (false, $"{VbtcOwnerDeposit.UnverifiableReason} (contract {input.SCUID})");

                    totalBalance = deposit.DepositBalance + ledgerBalance;
                }

                if (totalBalance < input.Amount && deposit.Status != OwnerDepositStatus.Trusted)
                {
                    // Owner branch at block verification trusts the crafter's ElectrumX check —
                    // same rule as the single shape.
                    if (!(isRequesterOwner && VbtcOwnerDeposit.LeftToTheProducer(deposit, blockVerify)))
                        return (false, $"Insufficient vBTC balance for withdrawal input {input.SCUID}. Available: {totalBalance}, Requested: {input.Amount}");
                }
            }

            return (true, string.Empty);
        }

        /// <summary>
        /// NEW-17: the payments StateData.CompleteSaleSmartContract applies (SameBlockDebitGuard.SalePaidTransactions):
        /// positive amounts, paid by the buyer (NextOwner), as separate transactions,
        /// to the seller (current owner) and - only when the contract has a royalty feature - to its royalty payee; the
        /// data's Royalty flag must match the contract, and together they cover the price (existing 1 VFX tolerance).
        /// From Globals.SalePaymentSharesHeight each payment also covers its own share of the price and the completion
        /// carries no other entry.
        /// </summary>
        internal static string? SalePaymentError(Transaction txRequest, bool? royaltyFlag, SmartContractStateTrei sc, SmartContractMain scMain, long? height = null)
        {
            var royaltyFeat = scMain.Features?.FirstOrDefault(x => x.FeatureName == FeatureName.Royalty);
            var contractRoyalty = royaltyFeat != null;
            if ((royaltyFlag == true) != contractRoyalty)
                return "The sale's Royalty flag must match the contract's royalty feature.";
            if (!(sc.PurchaseAmount > 0M))
                return "Sale price must be greater than zero.";

            var amountError = LedgerIntegrityRules.SaleAmounts(txRequest, height);
            if (amountError != null)
                return amountError;

            var paid = SameBlockDebitGuard.SalePaidTransactions(txRequest, height);
            if (paid.Count == 0 || (contractRoyalty && paid.Count != 2))
                return "Sale payments are missing.";

            var royaltyPayTo = contractRoyalty ? ((RoyaltyFeature)royaltyFeat!.FeatureFeatures).RoyaltyPayToAddress : null;
            // The royalty is credited to the account this text names, looked up through the collation: an alias of a
            // real address (a character one platform's tables ignore) was that account on some nodes and a new one on
            // others. From the path-audit rules it is a VFX address (round 27).
            if (contractRoyalty && (height ?? ((Globals.LastBlock?.Height ?? 0) + 1)) >= Globals.PathAuditRulesHeight
                && (string.IsNullOrEmpty(royaltyPayTo) || !AddressValidateUtility.ValidateRBXAddress(royaltyPayTo)))
                return "The contract's royalty address is not a VFX address.";
            foreach (var (p, toPayee) in paid)
            {
                if (p.FromAddress != sc.NextOwner)
                    return "Every sale payment must come from the buyer.";
                var expectedTo = toPayee ? royaltyPayTo : sc.OwnerAddress;
                if (p.ToAddress != expectedTo)
                    return $"Sale payment is sent to {p.ToAddress}, but must be sent to {expectedTo}.";
                // No inner hash/signature check here: the buyer signs the OUTER transaction, whose Data contains these
                // payments, and JSON parsing drops trailing zeros (0.00000790 -> 0.0000079), so a recomputed inner hash
                // differs for honest payments (it refused mainnet history from block 899,466 - sixth review).
            }
            // One payment tagged "1/2" and "2/2" is selected (and paid) twice by the apply but counted once here.
            if (contractRoyalty && ReferenceEquals(paid[0].Tx, paid[1].Tx))
                return "The seller and royalty payments must be separate transactions.";
            if (paid.Sum(x => x.Tx.Amount) < sc.PurchaseAmount - 1.0M)
                return "Sale payments do not cover the price.";

            // Each payment covers its own share of the listed price, and nothing else is carried: the shares are
            // taken from the price the listing recorded, never from the entries the completion brings.
            if ((height ?? ((Globals.LastBlock?.Height ?? 0) + 1)) >= Globals.SalePaymentSharesHeight)
            {
                if ((ConsensusData.ParseObjectNoDates(txRequest.Data, height ?? ((Globals.LastBlock?.Height ?? 0) + 1))["Transactions"] as JArray)?.Count != paid.Count)
                    return "A sale completion may carry only the payments it makes.";
                var price = sc.PurchaseAmount!.Value;
                var royaltyRate = contractRoyalty ? ((RoyaltyFeature)royaltyFeat!.FeatureFeatures).RoyaltyAmount : 0M;
                if (royaltyRate < 0M || royaltyRate >= 1M)
                    return "The contract's royalty must be at least 0% and below 100%.";
                var royaltyDue = price * royaltyRate;
                foreach (var (p, toPayee) in paid)
                {
                    var due = toPayee ? royaltyDue : price - royaltyDue;
                    if (p.Amount < due - Globals.SalePaymentShareTolerance)
                        return $"Sale payment to {p.ToAddress} is {p.Amount}, below its share of the price ({due}).";
                }
            }
            return null;
        }

        /// <summary>
        /// Judges a transaction. A fault of this node met while judging it (a NodeStateFaultException: its store could not be
        /// read) is no verdict, whatever a catch on the way answered: it is thrown, so a block carrying the transaction is
        /// not judged now and is asked again (never noted as refused for its contents, never held against its producer),
        /// and a transaction offered alone is not taken now (never refused, so no peer is penalised for it).
        /// </summary>
        public static async Task<(bool, string)> VerifyTX(Transaction txRequest, bool blockDownloads = false, bool blockVerify = false, bool twSkipVerify = false, Dictionary<string, long> processedNonces = null, bool skipPrivatePlonkProofVerification = false, long? blockHeight = null, long? blockTimestamp = null, string? blockValidator = null, ProposalReceipts? proposalReceipts = null)
        {
            using var faults = NodeStateFaultException.Watching();
            // A vault's young sats, backing and sweep fees, read once per vault for this judgment (or for the block or pool
            // pass it is part of): each owner debit and each figure rule read them again. An admission alone also takes what
            // earlier admissions read at this tip, across writes of other vaults.
            using var vaultFigures = VerifiedXCore.Bitcoin.Attestation.VaultFigureReads.Open(
                admission: blockHeight == null && !blockVerify && !blockDownloads);
            // And each vault's keys, read once per vault for the same (VaultKeyCheckReads).
            using var vaultKeys = VerifiedXCore.Bitcoin.Attestation.VaultKeyCheckReads.Open();
            // From StoredReadBudgetHeight (the block's height; admission: tip + 1) every contract body read while the
            // transaction is judged runs within a budget of its own, and a read a limit stops refuses it.
            var readHeight = blockHeight ?? (Globals.LastBlock?.Height ?? 0) + 1;
            // Below it no budget, also when the caller (an API request) opened a scope: judged the same on every path.
            using var noScope = readHeight >= Globals.StoredReadBudgetHeight ? null : VerifiedXCore.Trillium.ContractReadScope.Suspend();
            using var reads = readHeight >= Globals.StoredReadBudgetHeight ? VerifiedXCore.Trillium.ContractReadScope.Begin(readHeight) : null;
            (bool, string) verdict;
            try { verdict = await JudgeTX(txRequest, blockDownloads, blockVerify, twSkipVerify, processedNonces, skipPrivatePlonkProofVerification, blockHeight, blockTimestamp, blockValidator,
                blockHeight == null && !blockDownloads && !blockVerify ? proposalReceipts : null); }
            catch (VerifiedXCore.Trillium.ContractReadLimitException) when (reads?.Stopped != null) { verdict = (false, ""); }
            // A fault of this node's store met while judging (a row that no longer reads back) is no verdict, in the one form
            // every caller takes as such.
            catch (Exception ex) when (ex is not NodeStateFaultException && StateData.IsNodeLocalFault(ex))
            { throw new NodeStateFaultException($"Transaction {txRequest?.Hash} could not be judged on this node: {ex.Message}", ex); }
            // A rule that throws on what the transaction says refuses it, on every node alike: thrown on, the block carrying it
            // was refused without being refused for its contents, so its producer kept its turn at that height.
            catch (Exception ex) when (StateData.IsTransactionDataFault(ex)) { verdict = (false, UnreadableDataPrefix + $"{ex.GetType().Name}: {ex.Message}"); }
            if (faults.Seen is { } fault)
                throw new NodeStateFaultException($"Transaction {txRequest?.Hash} could not be judged on this node: {fault.Message}", fault);
            if (reads?.Stopped is { } stopped)
                return (false, $"Contract code costs more to read than a contract may: {stopped}");
            return verdict;
        }

        private static async Task<(bool, string)> JudgeTX(Transaction txRequest, bool blockDownloads, bool blockVerify, bool twSkipVerify, Dictionary<string, long> processedNonces, bool skipPrivatePlonkProofVerification, long? blockHeight, long? blockTimestamp, string? blockValidator, ProposalReceipts? proposalReceipts)
        {
            // The signatures in it are judged at its block's height (SignatureSpelling).
            using var spelling = blockHeight is { } judged ? SignatureSpelling.Judging(judged) : null;
            bool txResult = false;
            bool runReserveCheck = true;
            // The hash and signature checks are asked for at several places below, each before the work it guards; a
            // check this run has passed is not computed again for the same content (SenderChecksPassed).
            var senderChecks = new SenderChecksPassed();
            // The time this transaction's rules are judged at: its block's timestamp in block validation from
            // Globals.PathAuditRulesHeight, the node's clock (null) otherwise. See LedgerIntegrityRules.BlockTime.
            var blockTime = LedgerIntegrityRules.BlockTime(blockHeight, blockTimestamp);
            // And contract code read while this transaction is judged is read as of its block (ContractClock).
            using var contractClock = blockHeight != null ? ContractClock.ForBlock(blockTime, blockHeight.Value) : null;

            // NEW-27: a whitelisted transaction skips validation only in block validation and only with the content its
            // hash commits to (the carried Hash alone used to skip every check).
            if (LedgerIntegrityRules.IsHonoredWhitelistEntry(txRequest, blockHeight))
                return (true, "");

            // The size cap, before any rule reads the transaction's data: the rules below parse it and look up what it
            // names, so their work is bounded by the cap. The same check as the one further down, which every
            // transaction that gets there must pass, so only the order of refusals changes. Private and attestation
            // transactions have their own caps in their own validators.
            if (!PrivateTransactionTypes.IsPrivateTransaction(txRequest.TransactionType)
                && !VerifiedXCore.Bitcoin.Attestation.BtcAttestTx.IsAttestationType(txRequest.TransactionType))
            {
                var atAdmission = blockHeight == null && !blockVerify && !blockDownloads;
                var measured = atAdmission ? AsCarriedInABlock(txRequest) : txRequest;
                // The largest cap any transaction has, first: choosing a transaction's own cap can read its data.
                var largestTxSize = Math.Max(LedgerIntegrityRules.DefaultMaxTxSizeBytes, Globals.MaxVbtcVaultTxSizeBytes);
                if (!VerifyTXSize(measured, largestTxSize))
                    return (false, $"This transactions is too large. Max size allowed is {largestTxSize / 1024} kb.");
                // Choosing its own cap can also read the code of the contract its data names: at admission that waits for the
                // check further down, once the sender's signature has been checked.
                if (!atAdmission)
                {
                    var earlyMaxTxSize = LedgerIntegrityRules.MaxTxSizeBytes(txRequest, blockHeight ?? ((Globals.LastBlock?.Height ?? 0) + 1));
                    if (!VerifyTXSize(measured, earlyMaxTxSize))
                        return (false, $"This transactions is too large. Max size allowed is {earlyMaxTxSize / 1024} kb.");
                }
            }

            // From TransactionsAsWrittenHeight a block over a transaction without a leaf has no root and is refused at it. Outside
            // a block such a transaction is refused here, so none is admitted to a pool or proposed.
            if (blockHeight == null && (Globals.LastBlock?.Height ?? 0) + 1 >= Globals.TransactionsAsWrittenHeight && Block.TransactionLeaf(txRequest) == null)
                return (false, "This transaction can be in no block: one of its texts holds half of a surrogate pair, or its hash is not hex.");

            // Data with a JSON comment reads as no call to the rules below and as a call to the code that runs it, so it is
            // refused before any rule or contract code reads it: at admission always, in a block from JsonCommentDataRuleHeight.
            if ((blockHeight == null || blockHeight >= Globals.JsonCommentDataRuleHeight) && LedgerIntegrityRules.DataHasJsonComment(txRequest.Data))
                return (false, "A transaction's Data may not carry a JSON comment.");

            // Data that starts or ends with whitespace was stored without it by nodes whose block store trims text, so a block
            // carrying it failed its hash wherever it was served from storage: refused at admission always, in a block from
            // DataEdgeWhitespaceHeight.
            if ((blockHeight == null || blockHeight >= Globals.DataEdgeWhitespaceHeight) && LedgerIntegrityRules.DataHasEdgeWhitespace(txRequest.Data))
                return (false, "A transaction's Data may not start or end with whitespace.");

            // Data one JSON reader takes and another throws on, over text shaped as a date, does not read the same to every
            // rule below: refused at admission always, in a block from SameBlockReadsHeight. A withdrawal request this node holds
            // to put back on the chain was mined as it is, and goes in again while blocks still take it.
            if ((blockHeight == null || blockHeight >= Globals.SameBlockReadsHeight) && ConsensusData.DateTextRefusal(txRequest) is { } dateTextError
                && (blockHeight != null || !Bitcoin.FROST.SignedRequestCarry.GoesBackAsMined(txRequest)))
                return (false, dateTextError);

            // From StrictDataReaderHeight Data that is a JSON object or array is read by one strict reader in validation
            // and in state application; Data that reader refuses is refused here, before any rule reads it, on admission
            // and in a block.
            var dataReaderHeight = blockHeight ?? ((Globals.LastBlock?.Height ?? 0) + 1);
            var strictDataError = ConsensusData.Refusal(txRequest, dataReaderHeight);
            if (strictDataError != null)
                return (false, strictDataError);

            // NEW-18: one reading of the hash preimage (Data and UnlockTime are joined without a separator).
            var preimageError = LedgerIntegrityRules.CanonicalPreimage(txRequest);
            if (preimageError != null)
                return (false, preimageError);

            // One spelling of Amount and Fee from Globals.CanonicalInputHeight, judged as the transaction arrived: before
            // admission re-spells it below, which would hide a whole Amount sent without a decimal point.
            var spellingError = LedgerIntegrityRules.CanonicalAmountAndFee(txRequest, blockHeight ?? ((Globals.LastBlock?.Height ?? 0) + 1));
            if (spellingError != null)
                return (false, spellingError);

            // At admission a transaction is judged, and kept, with its Amount and Fee spelled as a block carries them
            // (the hash covers the spelling). Block validation reads a block's transactions as they are.
            if (blockHeight == null && !blockVerify && !blockDownloads)
                LedgerIntegrityRules.SpellAsABlockCarriesIt(txRequest);

            // The rules below look up chain state once for each contract, vault or lock the data names. Before any of
            // them: a private or attestation transaction is within its own cap, a shield is signed by its sender, an
            // attestation transaction is accepted by its own validator, and every other transaction is signed by its sender
            // and names no more entries than its kind allows. Each is a check the transaction must pass further down (or in
            // its own validator) to be accepted, so only the order of refusals changes. The one new rule is the count of
            // contracts an unshield or private transfer names, from Globals.PrivateTxContractsNamedHeight.
            (bool, string)? attestationVerdict = null;
            if (PrivateTransactionTypes.IsPrivateTransaction(txRequest.TransactionType))
            {
                if (txRequest.Data != null && txRequest.Data.Length > Globals.MaxPrivateTxDataSize)
                    return (false, $"Private transaction Data exceeds MaxPrivateTxDataSize ({Globals.MaxPrivateTxDataSize}).");
                if (PrivateTransactionTypes.IsTransparentShield(txRequest.TransactionType))
                {
                    // A shield is signed by its sender over its private hash: the last two checks of its own validator,
                    // which every shield it accepts passes, judged at the same height and read the same way.
                    if (!PrivateTransactionValidatorService.VerifyPrivateHash(txRequest, dataReaderHeight))
                        return (false, "This transactions hash is not equal to the private hash.");
                    if (SignatureError(txRequest) is { } shieldSignatureError)
                        return (false, shieldSignatureError);
                    // ... its sender has an account, which its own validator refuses it without in the same words (so only
                    // the order of refusals changes), and it names no more inputs than a transfer may (EntryLimitRefusal,
                    // from Globals.TransferInputsCapHeight) and, from Globals.ShieldContractsNamedHeight, no more contracts
                    // than an unshield or private transfer may (a new rule): a shield from a fresh key or carrying many
                    // entries no longer has what its data names looked up first.
                    if (StateData.GetSpecificAccountStateTrei(txRequest.FromAddress) == null)
                        return (false, NewAccountNoBalanceReason);
                    if (EntryLimitRefusal(txRequest, dataReaderHeight) is { } shieldEntryLimitRefusal)
                        return (false, shieldEntryLimitRefusal);
                    if (dataReaderHeight >= Globals.ShieldContractsNamedHeight
                        && LedgerIntegrityRules.ReferencedContractUids(txRequest, anyValue: true).Count > PrivateTransactionValidatorService.MaxContractsNamed)
                        return (false, PrivateTransactionValidatorService.TooManyShieldContractsNamedReason);
                }
                // An unshield or private transfer is authorized only by its proof, checked last: from the height, the
                // contracts its Data names are counted before any is looked up (a new rule, not a reordering).
                else
                {
                    // From Globals.PrivateTxEntryLimitsHeight, before any lookup: no more inputs than a transfer may carry
                    // (the holder limit reads them as a transfer's and looks up the vault of each), and the contracts counted
                    // whatever their fields' values (a number is read as a UID and looked up). New rules.
                    if (dataReaderHeight >= Globals.PrivateTxEntryLimitsHeight)
                    {
                        if (TransferInputsRead(txRequest) is { Count: > Bitcoin.Services.VBTCService.MaxMultiTransferInputs })
                            return (false, $"A vBTC transfer carries at most {Bitcoin.Services.VBTCService.MaxMultiTransferInputs} inputs.");
                        if (LedgerIntegrityRules.ReferencedContractUids(txRequest, anyValue: true).Count > PrivateTransactionValidatorService.MaxContractsNamed)
                            return (false, PrivateTransactionValidatorService.TooManyContractsNamedReason);
                    }
                    if (dataReaderHeight >= Globals.PrivateTxContractsNamedHeight
                        && LedgerIntegrityRules.ReferencedContractUids(txRequest).Count > PrivateTransactionValidatorService.MaxContractsNamed)
                        return (false, PrivateTransactionValidatorService.TooManyContractsNamedReason);
                }
            }
            else if (VerifiedXCore.Bitcoin.Attestation.BtcAttestTx.IsAttestationType(txRequest.TransactionType))
            {
                // Measured as BtcAttestTxValidator.Verify measures it.
                if (!VerifyTXSize(blockHeight == null ? AsCarriedInABlock(txRequest) : txRequest, VerifiedXCore.Bitcoin.Attestation.BtcAttestRules.MaxReportTxBytes))
                    return (false, $"This transaction is too large. Max size allowed is {VerifiedXCore.Bitcoin.Attestation.BtcAttestRules.MaxReportTxBytes / 1024} kb.");
                // Its own validator, with the same arguments as below where its verdict is returned: it reads chain state and
                // the mempool and writes nothing, and every attestation transaction accepted is accepted by it, so judging it
                // here, before the contracts the data names are looked up, changes only which refusal comes first.
                attestationVerdict = await VerifiedXCore.Bitcoin.Attestation.BtcAttestTxValidator.Verify(txRequest, blockHeight ?? ((Globals.LastBlock?.Height ?? 0) + 1), blockDownloads, admission: blockHeight == null, blockTimestamp: blockTimestamp);
                if (!attestationVerdict.Value.Item1)
                    return attestationVerdict.Value;
            }
            else
            {
                // Evidence at admission: the cheap structural checks first (size, form, kind, window, the signer's bond, the
                // offence's record), before the sender's account and signature, and long before the check's own signature and
                // membership reads below. Node-local: a block is judged as before, by SlashingEvidence.Check.
                // A reserve's Recover() or CallBack() is taken into a mempool or a proposal only as a wallet writes one (node-local).
                if (blockHeight == null && !blockVerify && !blockDownloads && SameBlockDebitGuard.ReserveCallRefusal(txRequest) is { } reserveCall)
                    return (false, reserveCall);
                // Nor one whose own text no producer takes (TransactionData.NoProducerTakes): it would only use a proposal's check.
                if (blockHeight == null && !blockVerify && !blockDownloads && TransactionData.NoProducerTakes(txRequest) is { } noProducerTakes)
                    return (false, noProducerTakes);
                if (txRequest.TransactionType == TransactionType.VALIDATOR_EVIDENCE && blockHeight == null && !blockVerify && !blockDownloads
                    && SlashingEvidence.AdmissionRefusal(txRequest, (Globals.LastBlock?.Height ?? 0) + 1) is { Refusal: { } admissionRefusal } admissionVerdict)
                {
                    EvidenceAdmission.Note(admissionVerdict.ForGood);
                    return (false, admissionRefusal);
                }
                if (!senderChecks.HashMatches(txRequest, blockHeight ?? ((Globals.LastBlock?.Height ?? 0) + 1)))
                    return (txResult, "This transactions hash is not equal to the original hash.");
                if (senderChecks.SignatureError(txRequest) is { } senderSignatureError)
                    return (txResult, senderSignatureError);
                if (EntryLimitRefusal(txRequest, dataReaderHeight) is { } entryLimitRefusal)
                    return (txResult, entryLimitRefusal);
                // ... and, when it carries data, its sender has an account: the balance check below refuses a sender without
                // one in the same words, and every transaction of this branch reaches it, so only the order of refusals
                // changes. A fresh key's transaction no longer has the contracts and vaults its data names looked up first.
                if (!string.IsNullOrEmpty(txRequest.Data) && txRequest.TransactionType != TransactionType.TKNZ_WD_ARB
                    && StateData.GetSpecificAccountStateTrei(txRequest.FromAddress) == null)
                    return (txResult, NewAccountNoBalanceReason);
                // ... and it names no more contracts than its kind does when a wallet or caster makes it, counted whatever the
                // value of each contract field: a sender with an account no longer has hundreds of made-up contracts looked up
                // before its nonce and balance are checked. Outside block validation (admission, raw submission, the block
                // builder: choices of this node) at every height; in a block from Globals.TransparentContractsNamedHeight.
                if ((blockHeight == null || dataReaderHeight >= Globals.TransparentContractsNamedHeight)
                    && ContractsNamedRefusal(txRequest, dataReaderHeight) is { } contractsNamedRefusal)
                    return (txResult, contractsNamedRefusal);
            }

            // From here rules may read the contract code the transaction carries or names. At admission they do so in their turn,
            // and within what this node reads for one sender's refused transactions: in the place taken further down, once every
            // check that reads none has passed, or here already where a rule may first have to read whether a contract the
            // transaction names is a vault. The sender has signed it: its hash and signature were checked just above.
            var admission = blockHeight == null && !blockVerify && !blockDownloads;
            using var admissionReads = VerifiedXCore.Trillium.ContractAdmissionReads.For(txRequest, admission, dataReaderHeight, out var vaultChecks);
            if (vaultChecks) await admissionReads!.EnterAsync();

            // NEW-10: contract UIDs are exact (creation format; references equal the stored record's UID).
            var contractUidError = LedgerIntegrityRules.ContractUids(txRequest, blockHeight ?? ((Globals.LastBlock?.Height ?? 0) + 1));
            if (contractUidError != null)
                return (false, contractUidError);

            // Fund-loss audit item 1 (freeze): nothing is sent from a frozen address at/after AddressFreezeHeight.
            var frozenError = LedgerIntegrityRules.FrozenSender(txRequest, blockHeight ?? ((Globals.LastBlock?.Height ?? 0) + 1));
            if (frozenError != null)
                return (false, frozenError);

            // Nor from a reserve while its recovery goes on from block to block, and no contract is handed to it.
            var recoveringError = LedgerIntegrityRules.ReserveBeingRecovered(txRequest, blockHeight ?? ((Globals.LastBlock?.Height ?? 0) + 1));
            if (recoveringError != null)
                return (false, recoveringError);

            // Fund-loss audit item 10: a reserve cannot send or burn fungible tokens. FTKN_TX is whitelisted for
            // reserves and gets a Pending row, but the token apply moves the balance at once and neither CallBack()
            // nor Recover() restores token accounts - no 24h window, no recovery. Refused from the height.
            var reserveTokenError = LedgerIntegrityRules.ReserveTokenTransfer(txRequest, blockHeight ?? ((Globals.LastBlock?.Height ?? 0) + 1));
            if (reserveTokenError != null)
                return (false, reserveTokenError);


            // Height-gated vBTC privacy disable (inert until VbtcPrivacyDisableHeight is set).
            // Deterministic under replay/sync: block validation passes the block's own height;
            // mempool admission gates on the height the tx would mine into (tip + 1).
            var vbtcPrivacyGateHeight = blockHeight ?? (Globals.LastBlock.Height + 1);
            if (PrivateTransactionTypes.IsVbtcPrivateTransaction(txRequest.TransactionType)
                && vbtcPrivacyGateHeight >= Globals.VbtcPrivacyDisableHeight)
                return (false, "vBTC privacy transactions are temporarily disabled.");

            // A bonded validator's stake cannot be sent (ValidatorBond; from Globals.ValidatorBondHeight). Before the
            // branches below, so that a shield, which also takes VFX from its sender, is held to it as well.
            var bondRefusal = ValidatorBond.SpendRefusal(txRequest, blockHeight ?? ((Globals.LastBlock?.Height ?? 0) + 1));
            if (bondRefusal != null)
                return (false, bondRefusal);

            // A vault that is changing hands keeps its owner's balance; vBTC goes only to an address that can hold it.
            var vaultInTransitError = LedgerIntegrityRules.OwnerKeepsAVaultWholeWhileItChangesHands(txRequest)
                // ... and a watched vault does not change hands while it holds a large deposit that is still young.
                ?? LedgerIntegrityRules.VaultChangesHandsWithMatureCoins(txRequest, blockHeight ?? ((Globals.LastBlock?.Height ?? 0) + 1))
                ?? LedgerIntegrityRules.VbtcRecipientCanHoldIt(txRequest, blockHeight ?? ((Globals.LastBlock?.Height ?? 0) + 1))
                // A watched vault holds at most so many holders with a balance, so its ledger stays within one document.
                ?? VerifiedXCore.Bitcoin.Attestation.BtcVaultLedger.HolderLimitRefusal(txRequest, blockHeight ?? ((Globals.LastBlock?.Height ?? 0) + 1))
                // ... and an unlock from the bridge leaves its destination nothing or at least the vault's smallest position.
                ?? VerifiedXCore.Bitcoin.Attestation.BtcVaultLedger.PoolUnlockPositionRefusal(txRequest, blockHeight ?? ((Globals.LastBlock?.Height ?? 0) + 1))
                // ... and its document does not grow by a sale's key without bound (round 9).
                ?? VerifiedXCore.Bitcoin.Attestation.BtcVaultLedger.SaleRefusal(txRequest, blockHeight ?? ((Globals.LastBlock?.Height ?? 0) + 1))
                // Addresses and looked-up identifiers in plain ASCII (round 26); before the private branch, whose
                // addresses resolve names too.
                ?? LedgerIntegrityRules.IdentifiersArePlainAscii(txRequest, blockHeight ?? ((Globals.LastBlock?.Height ?? 0) + 1))
                // VFX goes to an address somebody can sign for (round 27).
                ?? LedgerIntegrityRules.VfxRecipientCanHoldIt(txRequest, blockHeight ?? ((Globals.LastBlock?.Height ?? 0) + 1))
                // What a token transaction adds to a document read whole later is bounded (round 33).
                ?? LedgerIntegrityRules.TokenDocumentLimits(txRequest, blockHeight ?? ((Globals.LastBlock?.Height ?? 0) + 1))
                // Nothing is addressed to a name: the applies credit the ToAddress as written.
                ?? LedgerIntegrityRules.RecipientIsNotAName(txRequest, blockHeight ?? ((Globals.LastBlock?.Height ?? 0) + 1))
                // The recipient is this network's (at admission at every height).
                ?? LedgerIntegrityRules.RecipientIsThisNetworks(txRequest, blockHeight ?? ((Globals.LastBlock?.Height ?? 0) + 1), admission: blockHeight == null && !blockVerify && !blockDownloads)
                // The fee reads one way in the hash: amount digits cannot move into it.
                ?? LedgerIntegrityRules.FeeBelowOneVfx(txRequest, blockHeight ?? ((Globals.LastBlock?.Height ?? 0) + 1))
                // A reserve moves VFX only in a TX, which CallBack() and Recover() can return.
                ?? LedgerIntegrityRules.ReserveMovesVfxOnlyByTransfer(txRequest, blockHeight ?? ((Globals.LastBlock?.Height ?? 0) + 1))
                // A contract call is in the shape its apply reads.
                ?? LedgerIntegrityRules.ContractCallIsArrayForm(txRequest, blockHeight ?? ((Globals.LastBlock?.Height ?? 0) + 1));
            if (vaultInTransitError != null)
                return (false, vaultInTransitError);

            if (PrivateTransactionTypes.IsPrivateTransaction(txRequest.TransactionType))
            {
                var privateVerdict = await PrivateTransactionValidatorService.VerifyPrivateTX(txRequest, blockDownloads, blockVerify, twSkipVerify, processedNonces, skipPrivatePlonkProofVerification, blockHeight, blockTimestamp);
                // Log-only, for one that passed every check: the fields its payload does not define (once per transaction,
                // names only). Refuses nothing.
                if (privateVerdict.Item1)
                    PrivateTxUnknownFields.Note(txRequest);
                return privateVerdict;
            }

            // Bitcoin attestation: sender-less transactions with their own rules, judged from chain state alone. Block
            // validation passes the block's height; admission the height the transaction would be mined at.
            // Judged by its validator before the rules above (attestationVerdict).
            if (VerifiedXCore.Bitcoin.Attestation.BtcAttestTx.IsAttestationType(txRequest.TransactionType))
                return attestationVerdict!.Value;

            // From the enforcement height: vaults created before the recording height are frozen, and the transactions
            // only the earlier way of working needs are refused for every vault. It asks whether each contract drawn on is a
            // vault: at admission the code of those the transaction names is read before it, a turn at a time. From
            // Globals.ContractTextReadCountHeight it asks that of none, so none is read for what it refuses without; a vault whose
            // own code tells whether it is frozen has that read then, in a turn too, and the transaction is asked about again. (A
            // producer's pass over its pool takes no turns: there, as in a block, it is read where it is asked.)
            var freezeUnread = admission && !VerifiedXCore.Trillium.ContractReadWork.InBlock && dataReaderHeight >= Globals.ContractTextReadCountHeight ? new List<string>() : null;
            if (admissionReads != null && VerifiedXCore.Bitcoin.Attestation.BtcLegacyFreeze.Active(dataReaderHeight)
                && (freezeUnread == null ? VerifiedXCore.Bitcoin.Attestation.BtcLegacyFreeze.RetiredTypeRefusal(txRequest, dataReaderHeight)
                    : VerifiedXCore.Bitcoin.Attestation.BtcLegacyFreeze.Refusal(txRequest, dataReaderHeight, new List<string>())) == null)
                await admissionReads.ReadVaultChecksAsync(dataReaderHeight);
            var legacyFreezeRefusal = VerifiedXCore.Bitcoin.Attestation.BtcLegacyFreeze.Refusal(txRequest, dataReaderHeight, freezeUnread);
            if (legacyFreezeRefusal == null && freezeUnread is { Count: > 0 })
                legacyFreezeRefusal = await VerifiedXCore.Trillium.ContractAdmissionReads.FreezeRefusalAsync(admissionReads, txRequest, freezeUnread, dataReaderHeight);
            if (legacyFreezeRefusal != null)
                return (false, legacyFreezeRefusal);

            // At admission, the smallest-position rule the producer and every block apply (SameBlockDebitGuard): a vBTC
            // debit under it is refused here with its reason, not admitted, reported as sent and never mined.
            if (blockHeight == null && !blockVerify && !blockDownloads)
            {
                var positionRefusal = SameBlockDebitGuard.MinimumPositionRefusal(txRequest);
                if (positionRefusal != null)
                    return (false, positionRefusal);
            }

            // Withdrawals on a vault the chain watches: no completion transaction, no vote, cancellation only before
            // the Bitcoin transaction is fixed, and a destination that is a Bitcoin address.
            // The fee raise (type 44) is new with the attestation: not accepted before the recording height, as the other
            // new types are not. Its refusal below runs only from that height, and before it a 9.x node took a type 44
            // that 8.x nodes, still peers until then, refuse: one transaction's fee to split them (fourth review, round 5).
            if (txRequest.TransactionType == TransactionType.VBTC_V2_COIN_PIN
                && !VerifiedXCore.Bitcoin.Attestation.BtcAttestRules.Recording(blockHeight ?? ((Globals.LastBlock?.Height ?? 0) + 1)))
                return (false, "A withdrawal's fee is raised only from the Bitcoin attestation's recording height.");
            // An S3C vault's move request (type 53) is new with its height: refused before it, recording or not, so no build
            // takes one that an older build refuses.
            if (txRequest.TransactionType == TransactionType.VBTC_V2_S3C_VAULT_MOVE
                && (!VerifiedXCore.Bitcoin.Attestation.BtcVaultKeys.MoveActive(blockHeight ?? ((Globals.LastBlock?.Height ?? 0) + 1))
                    || !VerifiedXCore.Bitcoin.Attestation.BtcAttestRules.Recording(blockHeight ?? ((Globals.LastBlock?.Height ?? 0) + 1))))
                return (false, "An S3C vault is moved by its owner only from the S3C vault move height.");

            // A bridge exit is checked against the bridge's locks and exits below only once its sender signed it: the same
            // hash and signature checks every transaction passes further down, so only the order of refusals changes.
            if (txRequest.TransactionType == TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC)
            {
                if (!senderChecks.HashMatches(txRequest, blockHeight ?? ((Globals.LastBlock?.Height ?? 0) + 1)))
                    return (txResult, "This transactions hash is not equal to the original hash.");
                if (senderChecks.SignatureError(txRequest) is { } exitSignatureError)
                    return (txResult, exitSignatureError);
            }
            // ... and an exit, its completion or its failure, where its branch below holds it to the committee, only once its
            // sender is a committee caster: reading whether its burn was used, or finding its exit, reads the bridge's exit
            // records. The same check, moved up from each branch.
            var exitSubmitterHeight = blockHeight ?? (Globals.LastBlock.Height + 1);
            var isExit = txRequest.TransactionType == TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC;
            var isExitClose = txRequest.TransactionType == TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC_COMPLETE || txRequest.TransactionType == TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC_FAIL;
            if ((isExit && exitSubmitterHeight >= Globals.BridgeBurnBindingHeight && exitSubmitterHeight >= Globals.BridgeIntraBlockGuardHeight)
                || (isExitClose && exitSubmitterHeight >= Globals.BridgeIntraBlockGuardHeight))
            {
                try
                {
                    var (exitSubmitterOk, exitSubmitterReason) = BridgeTxRules.CheckSubmitter(txRequest.FromAddress, BridgeCasterConsensus.CountingCommitteeForHeight(exitSubmitterHeight));
                    if (!exitSubmitterOk) return (txResult, exitSubmitterReason);
                }
                catch (Exception ex)
                {
                    // As each branch below answers a fault in its checks.
                    ErrorLogUtility.LogError($"Failed to validate {txRequest.TransactionType}: {ex}", "TransactionValidatorService.VerifyTX()");
                    return (txResult, isExit ? "Failed to validate bridge exit to BTC transaction." : "Failed to validate bridge exit to BTC complete transaction.");
                }
            }

            // Only from the recording height (no vault is watched before it): both read the transaction's data first and
            // refuse what they cannot read, which older builds did not do for historical blocks (fourth review, round 4).
            var watchedWithdrawalRefusal = VerifiedXCore.Bitcoin.Attestation.BtcAttestRules.Recording(blockHeight ?? ((Globals.LastBlock?.Height ?? 0) + 1))
                ? VerifiedXCore.Bitcoin.Attestation.BtcWithdrawals.Refusal(txRequest, blockHeight ?? ((Globals.LastBlock?.Height ?? 0) + 1)) ?? VerifiedXCore.Bitcoin.Attestation.BtcWithdrawals.ExitRefusal(txRequest, blockHeight ?? ((Globals.LastBlock?.Height ?? 0) + 1))
                : null;
            if (watchedWithdrawalRefusal != null)
                return (false, watchedWithdrawalRefusal);
            // While this node's withdrawal store is being rebuilt, a row put back reads "requested" until the rebuild brings
            // it to how its withdrawal ended, so a completion, cancel or vote judged against it now could be judged otherwise
            // by every other node. From the path-audit rules none is taken meanwhile, refused as a missing row is (reported,
            // not read as state corruption).
            if ((txRequest.TransactionType == TransactionType.VBTC_V2_WITHDRAWAL_COMPLETE || txRequest.TransactionType == TransactionType.VBTC_V2_WITHDRAWAL_CANCEL
                    || txRequest.TransactionType == TransactionType.VBTC_V2_WITHDRAWAL_VOTE)
                && (blockHeight ?? ((Globals.LastBlock?.Height ?? 0) + 1)) >= Globals.PathAuditRulesHeight
                && Bitcoin.Services.VBTCWithdrawalStoreRebuildService.IsRunning)
                return (txResult, WithdrawalStoreRebuildingReason);
            // A cancellation on such a vault has passed its whole rule just above; the vote-based rules below are not its.
            var watchedCancel = txRequest.TransactionType == TransactionType.VBTC_V2_WITHDRAWAL_CANCEL
                && VerifiedXCore.Bitcoin.Attestation.BtcWithdrawals.IsWatched(txRequest);

            var accStTrei = StateData.GetAccountStateTrei();
            var from = StateData.GetSpecificAccountStateTrei(txRequest.FromAddress);

            //Balance Check
            if (from == null && txRequest.TransactionType != TransactionType.TKNZ_WD_ARB)
            {
                return (txResult, NewAccountNoBalanceReason);
            }
            else
            {
                if (from != null && from.Balance < (txRequest.Amount + txRequest.Fee))
                {
                    return (txResult, "The balance of this account is less than the amount being sent.");//balance was less than the amount they are trying to send.
                }
            }

            // HAL-067 Fix: Nonce validation to enforce sequential transaction ordering
            // Only enforced after TXHeightRule4 activation to avoid rejecting historical blocks
            if (Globals.LastBlock.Height > Globals.TXHeightRule4)
            {
                // The Bitcoin attestation's transactions have no sender and no nonce (their authority is their
                // signatures): two in one block (a report and a re-key) would otherwise both need nonce 0 of one name.
                if (txRequest.FromAddress != "Coinbase_BlkRwd" && txRequest.FromAddress != "Coinbase_TrxFees"
                    && !VerifiedXCore.Bitcoin.Attestation.BtcAttestTx.IsAttestationType(txRequest.TransactionType))
                {
                    long expectedNonce;
                    
                    if (processedNonces != null && processedNonces.ContainsKey(txRequest.FromAddress))
                    {
                        // During block validation: use tracked nonce from earlier TXs in this block
                        expectedNonce = processedNonces[txRequest.FromAddress];
                    }
                    else
                    {
                        // Regular mempool admission: use state trei nonce
                        expectedNonce = from != null ? from.Nonce : 0;
                    }
                    
                    if (txRequest.Nonce != expectedNonce)
                    {
                        return (txResult, $"{InvalidNonceReason}. Expected: {expectedNonce}, Received: {txRequest.Nonce}");
                    }
                    
                    // Update processed nonces tracker if provided
                    if (processedNonces != null)
                    {
                        processedNonces[txRequest.FromAddress] = expectedNonce + 1;
                    }
                }
            }

            if(txRequest.TransactionType == TransactionType.TKNZ_WD_ARB && txRequest.Amount > 0.00M)
                return (txResult, "This transaction type cannot have a send amount.");

            // A fee is never negative. The fee-exempt types below skip the "more than zero" rule, and nothing else bounded
            // the fee from below: apply takes Amount + Fee from the sender, so a negative fee credited it (fifth review,
            // round 36). Refused at admission at every height; in blocks from the path-audit height (a mainnet hotfix sets
            // its own).
            if (txRequest.Fee < 0M && (blockHeight == null || blockHeight.Value >= Globals.PathAuditRulesHeight))
                return (txResult, NegativeFeeReason);

            // FIND-004 FIX: Exempt vBTC V2 validator transactions from fee requirements (they must be free)
            if (txRequest.Fee <= 0 
                && txRequest.TransactionType != TransactionType.TKNZ_WD_ARB
                && txRequest.TransactionType != TransactionType.VBTC_V2_VALIDATOR_REGISTER
                && txRequest.TransactionType != TransactionType.VBTC_V2_VALIDATOR_EXIT
                && txRequest.TransactionType != TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT
                && txRequest.TransactionType != TransactionType.VBTC_V2_WITHDRAWAL_COMPLETE
                && txRequest.TransactionType != TransactionType.VBTC_V2_BRIDGE_UNLOCK
                && txRequest.TransactionType != TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK
                && txRequest.TransactionType != TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC
                && txRequest.TransactionType != TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC_COMPLETE
                && txRequest.TransactionType != TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC_FAIL
                && !(txRequest.TransactionType == TransactionType.VBTC_V2_BRIDGE_BURN_REFUND && (blockHeight ?? (Globals.LastBlock.Height + 1)) >= Globals.BridgeBurnRefundHeight)
                && !(txRequest.TransactionType == TransactionType.VALIDATOR_EVIDENCE && SlashingEvidence.Active(blockHeight ?? (Globals.LastBlock.Height + 1))))
            {
                return (txResult, "Fee cannot be less than or equal to zero.");
            }

            if(Globals.LastBlock.Height > Globals.TXHeightRule2) //around April 7, 2023 at 18:30 UTC
            {
                // FIND-004 FIX: Exempt vBTC V2 validator transactions from minimum fee requirements
                if (txRequest.Fee <= 0.000003M 
                    && txRequest.TransactionType != TransactionType.TKNZ_WD_ARB
                    && txRequest.TransactionType != TransactionType.VBTC_V2_VALIDATOR_REGISTER
                    && txRequest.TransactionType != TransactionType.VBTC_V2_VALIDATOR_EXIT
                    && txRequest.TransactionType != TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT
                    && txRequest.TransactionType != TransactionType.VBTC_V2_WITHDRAWAL_COMPLETE
                    && txRequest.TransactionType != TransactionType.VBTC_V2_BRIDGE_UNLOCK
                    && txRequest.TransactionType != TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK
                    && txRequest.TransactionType != TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC
                    && txRequest.TransactionType != TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC_COMPLETE
                    && txRequest.TransactionType != TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC_FAIL
                    && !(txRequest.TransactionType == TransactionType.VBTC_V2_BRIDGE_BURN_REFUND && (blockHeight ?? (Globals.LastBlock.Height + 1)) >= Globals.BridgeBurnRefundHeight)
                    && !(txRequest.TransactionType == TransactionType.VALIDATOR_EVIDENCE && SlashingEvidence.Active(blockHeight ?? (Globals.LastBlock.Height + 1))))
                {
                    return (txResult, "Fee cannot be less than 0.000003 VFX");
                }
            }

            if(!Globals.IsTestNet)
            {
                if (txRequest.ToAddress.StartsWith("xRBX") && txRequest.FromAddress.StartsWith("xRBX"))
                    return (txResult, "Reserve accounts cannot send to another Reserve Account.");
            }

            //REMOVE AFTER ENABLED!
            //if (txRequest.ToAddress.StartsWith("xRBX"))
            //    return (txResult, "Reserve accounts are not unlocked and you may not send transactions to them yet.");

            //if (txRequest.ToAddress != "Adnr_Base" && txRequest.ToAddress != "DecShop_Base" && txRequest.ToAddress != "Topic_Base" && txRequest.ToAddress != "Vote_Base")

            var recipientError = RecipientError(txRequest);
            if (recipientError != null)
                return (txResult, recipientError);

            if (Globals.LastBlock.Height > Globals.TXHeightRule1) //March 31th, 2023 at 03:44 UTC
            {
                if (txRequest.Amount < 0.0M && txRequest.FromAddress != "Coinbase_BlkRwd")
                {
                    return (txResult, "Amount cannot be less than or equal to zero.");
                }
            }

            // HAL-068 Fix: Timestamp validation using explicit blockDownloads parameter instead of semaphore state
            // Skip validation during block sync, enforce for new transactions
            if (blockTime != null)
            {
                // A withdrawal request a validator signed for may be older than that in a block one of its vault's key holders
                // produced (from Globals.VreeActivationHeight); everything else is refused as before.
                if (LedgerIntegrityRules.TimestampOutsideItsBlock(txRequest, blockTime.Value)
                    && LedgerIntegrityRules.AgedWithdrawalRequestRefusal(txRequest, blockHeight, blockTime.Value, blockValidator) is { } agedRefusal)
                    return (txResult, agedRefusal);
            }
            else if (!blockDownloads)
            {
                if (ClockRules.TimestampStale(txRequest))
                {
                    return (txResult, "The timestamp of this transaction is too old or too far in the future.");
                }
            }

            //Prev Tx in Block Check - this is to prevent someone sending a signed TX again
            var txExist = Globals.MemBlocks.ContainsKey(txRequest.Hash);
            if (txExist)
            {
                var mempool = TransactionData.GetPool();
                if (TransactionData.PoolHasMoreThan(mempool, 0))
                {
                    mempool.DeleteManySafe(x => x.Hash == txRequest.Hash);
                    TransactionData.ReleasePrivateMempoolNullifiersForTx(txRequest.Hash);
                }
                return (txResult, TX_ALREADY_SENT_REASON);
            }

            // Outside a block, what the state and the clock alone refuse further down is refused before any code is read, in the
            // same words: a producer's pool holds transactions that were valid when they came.
            if (blockHeight == null)
            {
                if (LedgerIntegrityRules.CreationRefusedByState(txRequest, dataReaderHeight) is { } creationRefusedByState)
                    return (txResult, creationRefusedByState);
                if (txRequest.FromAddress.StartsWith("xRBX") && txRequest.TransactionType != TransactionType.RESERVE && txRequest.UnlockTime != null
                    && ClockRules.ReserveUnlockTimeRefusal(txRequest, blockTime) is { } unlocksTooSoon)
                    return (txResult, unlocksTooSoon);
            }

            // From here to the function dispatch the rules read the contract code the transaction carries or names.
            if (admissionReads != null) await admissionReads.EnterAsync();

            // vBTC V2 vault transactions may be larger from VbtcVaultTxSizeHeight (see LedgerIntegrityRules.MaxTxSizeBytes);
            // block validation passes the block's height, admission the height the tx would mine into.
            var maxTxSize = LedgerIntegrityRules.MaxTxSizeBytes(txRequest, blockHeight ?? (Globals.LastBlock.Height + 1));
            if (!VerifyTXSize(admission ? AsCarriedInABlock(txRequest) : txRequest, maxTxSize))
            {
                return (txResult, $"This transactions is too large. Max size allowed is {maxTxSize / 1024} kb.");
            }

            //Hash Check
            if (!senderChecks.HashMatches(txRequest, blockHeight ?? ((Globals.LastBlock?.Height ?? 0) + 1)))
                return (txResult, "This transactions hash is not equal to the original hash.");

            // The signature before any rule that parses or runs carried contract code: every transaction that reaches this
            // point must pass the same check at the end of VerifyTX, so only the order of refusals changes, and a
            // transaction nobody signed never reaches the parser or the interpreter (fifth review, round 36).
            var earlySignatureError = senderChecks.SignatureError(txRequest);
            if (earlySignatureError != null)
                return (txResult, earlySignatureError);

            // Evidence of a validator's conflicting signatures: from its height, checked in full here, at admission, in block
            // building (against the parent) and in a block, from the two messages and chain data alone (SlashingEvidence).
            // It pays no fee. Only once the sender's account, nonce, size, hash and signature have passed: the check reads
            // the membership chain, the election's epoch and the bond, and a transaction from no account or signed by
            // nobody never reaches those reads.
            if (txRequest.TransactionType == TransactionType.VALIDATOR_EVIDENCE
                && SlashingEvidence.Judge(txRequest, blockHeight ?? ((Globals.LastBlock?.Height ?? 0) + 1),
                    admission: blockHeight == null && !blockVerify && !blockDownloads) is { Refusal: { } evidenceRefusal } evidenceVerdict)
            {
                EvidenceAdmission.Note(evidenceVerdict.ForGood); // node-local: the receiving route may penalise its relayer
                return (false, evidenceRefusal);
            }

            // The rules below read the contract call the dispatcher runs, or the transaction is refused.
            var contractCallError = LedgerIntegrityRules.ContractCallIsReadable(txRequest, blockHeight ?? ((Globals.LastBlock?.Height ?? 0) + 1))
                ?? LedgerIntegrityRules.VbtcDataKeysAreDistinct(txRequest, blockHeight ?? ((Globals.LastBlock?.Height ?? 0) + 1));
            if (contractCallError != null)
                return (txResult, contractCallError);

            // A rewrite from an address the function dispatch below refuses is refused here, before any rule reads a body.
            var rewriteSenderError = LedgerIntegrityRules.RewriteSenderRefusal(txRequest, dataReaderHeight);
            if (rewriteSenderError != null)
                return (txResult, rewriteSenderError);

            // A vBTC amount or fee rate is a JSON number, never text its readers would convert (from its height).
            var amountSpellingError = LedgerIntegrityRules.AmountsAreNumbers(txRequest, dataReaderHeight);
            if (amountSpellingError != null)
                return (txResult, amountSpellingError);

            // NEW-29: a carried contract body must be deterministic and terminate - checked on its syntax tree, before any
            // rule below runs the code.
            string? contractBodyError;
            long carriedReadUnits;
            using (var carriedWork = VerifiedXCore.Trillium.ContractReadWork.Begin()) // its units also count toward the block's (ContractReadWork)
            {
                contractBodyError = LedgerIntegrityRules.ContractBodyAllowed(txRequest, blockHeight ?? ((Globals.LastBlock?.Height ?? 0) + 1), inBlock: blockHeight != null);
                carriedReadUnits = carriedWork.Units;
            }
            if (proposalReceipts != null) proposalReceipts.CarriedReadUnits = carriedReadUnits;
            if (contractBodyError != null)
                return (txResult, contractBodyError);
            // From ContractBlockReadBudgetHeight one transaction never carries more read work than a whole block may hold:
            // selectable then means it fits a block.
            if ((blockHeight == null ? LedgerIntegrityRules.CarriedReadOverAdmissionRoom(carriedReadUnits, dataReaderHeight)
                    : LedgerIntegrityRules.CarriedReadOverBlockBudget(carriedReadUnits, dataReaderHeight)) is { } overBudget)
                return (txResult, overBudget);

            // NEW-26 (follow-up): a vBTC V2 vault's code (deposit address, DKG data) never changes after creation.
            var vaultCodeError = LedgerIntegrityRules.VaultCodeUnchanged(txRequest, blockHeight ?? ((Globals.LastBlock?.Height ?? 0) + 1));
            if (vaultCodeError != null)
                return (txResult, vaultCodeError);

            // A vBTC V2 vault is never burned: its ledger lives on the record Burn() deletes.
            var vaultBurnError = LedgerIntegrityRules.VaultNotBurned(txRequest, blockHeight ?? ((Globals.LastBlock?.Height ?? 0) + 1));
            if (vaultBurnError != null)
                return (txResult, vaultBurnError);

            // Fund-loss audit item 4: the inverse - a contract that is not a vault cannot be rewritten into one.
            var vaultRewriteError = LedgerIntegrityRules.VaultNotCreatedByRewrite(txRequest, blockHeight ?? ((Globals.LastBlock?.Height ?? 0) + 1));
            if (vaultRewriteError != null)
                return (txResult, vaultRewriteError);

            // Fund-loss audit item 9: a contract's Royalty feature never changes after creation.
            var royaltyRewriteError = LedgerIntegrityRules.RoyaltyUnchangedByRewrite(txRequest, blockHeight ?? ((Globals.LastBlock?.Height ?? 0) + 1));
            if (royaltyRewriteError != null)
                return (txResult, royaltyRewriteError);

            // A sold NFT's body is rewritten by its minter only when it was made to evolve.
            var evolutionError = LedgerIntegrityRules.EvolutionNeedsAnEvolvingContract(txRequest, blockHeight ?? ((Globals.LastBlock?.Height ?? 0) + 1));
            if (evolutionError != null)
                return (txResult, evolutionError);

            // NEW-28: legacy V1 vBTC is retired and frozen (height-gated; block height at verify, tip + 1 at admission).
            var v1FrozenError = LedgerIntegrityRules.VbtcV1Frozen(txRequest, blockHeight ?? (Globals.LastBlock.Height + 1), out var frozenUid);
            if (proposalReceipts != null) proposalReceipts.FrozenPaymentUid = frozenUid;
            if (v1FrozenError != null)
                return (txResult, v1FrozenError);

            // VX-02 (follow-up): a contract creation (Mint(), TokenDeploy(), vBTC V2 create) has its submitted body
            // decompiled - run in the Trillium interpreter - by the binding checks below. Check the signature first, so a
            // transaction nobody signed (naming any funded address) never reaches the interpreter. The hash check above
            // already binds the signed hash to this content. The same signature check still ends VerifyTX.
            if (LedgerIntegrityRules.CreatedContractUid(txRequest, blockHeight ?? ((Globals.LastBlock?.Height ?? 0) + 1)) != null)
            {
                var creationSignatureError = senderChecks.SignatureError(txRequest);
                if (creationSignatureError != null)
                    return (txResult, creationSignatureError);

                // Nothing is created under the UID of a vault the chain watches or ever watched.
                var watchedUidError = LedgerIntegrityRules.CreatedUidWasNeverWatched(txRequest, blockHeight ?? ((Globals.LastBlock?.Height ?? 0) + 1));
                if (watchedUidError != null)
                    return (txResult, watchedUidError);

                // Nor under a vault UID made for another address.
                var anothersVaultUidError = LedgerIntegrityRules.CreatedUidIsNotAnothersVault(txRequest, blockHeight ?? (Globals.LastBlock.Height + 1));
                if (anothersVaultUidError != null)
                    return (txResult, anothersVaultUidError);

                // Nor under the UID of a contract burned from the path-audit rules.
                var burnedUidError = LedgerIntegrityRules.CreatedUidWasNeverBurned(txRequest, blockHeight ?? (Globals.LastBlock.Height + 1));
                if (burnedUidError != null)
                    return (txResult, burnedUidError);

                // NEW-26: a vBTC V2 deposit address must be the validators' FROST key (height-gated; block height at
                // verify, tip + 1 at admission). Runs after the signature check (it decompiles the body too).
                var dkgAttestationError = LedgerIntegrityRules.VbtcV2DkgAttestation(txRequest, blockHeight ?? (Globals.LastBlock.Height + 1));
                if (dkgAttestationError != null)
                    return (txResult, dkgAttestationError);

                // NEW-28: no new V1 vBTC contract (decompiles the body too, so after the signature check).
                var v1CreationError = LedgerIntegrityRules.VbtcV1Creation(txRequest, blockHeight ?? (Globals.LastBlock.Height + 1));
                if (v1CreationError != null)
                    return (txResult, v1CreationError);
            }
            // The dispatch below reads a creation's, a sold contract's or a V1 contract's code in the same place. The others can
            // wait on the network there, and have only to know whether the contracts they name are vaults: asked here, and kept.
            if (admissionReads != null && !LedgerIntegrityRules.DispatchReadsContractCode(txRequest, dataReaderHeight))
            {
                await admissionReads.ReadVaultChecksAsync(dataReaderHeight);
                admissionReads.Leave();
            }

            if (txRequest.TransactionType != TransactionType.TX)
            {
                if (txRequest.TransactionType == TransactionType.NFT_TX 
                    || txRequest.TransactionType == TransactionType.NFT_MINT
                    || txRequest.TransactionType == TransactionType.NFT_BURN 
                    || txRequest.TransactionType == TransactionType.FTKN_MINT 
                    || txRequest.TransactionType == TransactionType.FTKN_TX
                    || txRequest.TransactionType == TransactionType.FTKN_BURN 
                    || txRequest.TransactionType == TransactionType.TKNZ_MINT 
                    || txRequest.TransactionType == TransactionType.TKNZ_TX
                    || txRequest.TransactionType == TransactionType.TKNZ_BURN 
                    || txRequest.TransactionType == TransactionType.SC_MINT 
                    || txRequest.TransactionType == TransactionType.SC_TX
                    || txRequest.TransactionType == TransactionType.SC_BURN
                    || txRequest.TransactionType == TransactionType.TKNZ_WD_ARB
                    || txRequest.TransactionType == TransactionType.TKNZ_WD_OWNER)
                {
                    try
                    {
                        var txData = txRequest.Data;
                        if(txData != null)
                        {
                            string scUID = "";
                            string function = "";
                            bool skip = false;
                            JToken? scData = null;
                            if (ConsensusData.IsStrict(dataReaderHeight))
                            {
                                // Read once by the strict reader, as state application reads it (LedgerIntegrityRules.DispatchedCall).
                                var root = ConsensusData.TryRead(txData, out var read, out _) ? read : null;
                                scData = root is JArray { Count: > 0 } calls ? calls[0] : null;
                                (function, scUID) = LedgerIntegrityRules.CallOf(root);
                                skip = true;
                            }
                            try
                            {
                                if (!skip)
                                {
                                    var scDataArray = ConsensusData.ParseArrayNoDates(txRequest.Data, dataReaderHeight);
                                    scData = scDataArray[0];

                                    function = (string?)scData["Function"];
                                    scUID = (string?)scData["ContractUID"];
                                    skip = true;
                                }
                            }
                            catch (Exception ex) { VerifiedXCore.Data.StateData.IsOutOfMemory(ex); }

                            try
                            {
                                if(!skip)
                                {
                                    var jobj = ConsensusData.ParseObjectNoDates(txData, dataReaderHeight);
                                    scUID = jobj["ContractUID"]?.ToObject<string?>();
                                    function = jobj["Function"]?.ToObject<string?>();
                                }
                            }
                            catch (Exception ex) { VerifiedXCore.Data.StateData.IsOutOfMemory(ex); }
                            

                            if (!string.IsNullOrWhiteSpace(function))
                            {
                                switch (function)
                                {
                                    case "Mint()":
                                        {
                                            var scStateTreiRec = SmartContractStateTrei.GetSmartContractState(scUID);
                                            if (scStateTreiRec != null)
                                                return (txResult, LedgerIntegrityRules.ContractAlreadyMinted);
                                            
                                            if(txRequest.FromAddress.StartsWith("xRBX"))
                                                return (txResult, "A reserve account may not mint a smart contract.");

                                            // VX-02: the body's embedded UID and MinterAddress must be the
                                            // transaction's; downstream readers of ContractData trust them.
                                            var mintBody = SmartContractDeployBinding.ReadPayload(txData, dataReaderHeight).Data;
                                            var mintBindingError = SmartContractDeployBinding.Validate(mintBody, scUID, txRequest.FromAddress, isTokenDeploy: false, out _);
                                            if (mintBindingError != null)
                                                return (txResult, mintBindingError);

                                            break;
                                        }

                                    case "TokenDeploy()":
                                        {
                                            var scStateTreiRec = SmartContractStateTrei.GetSmartContractState(scUID);
                                            if (scStateTreiRec != null)
                                                return (txResult, LedgerIntegrityRules.ContractAlreadyDeployed);
                                            
                                            if (txRequest.FromAddress.StartsWith("xRBX"))
                                                return (txResult, "A reserve account may not deploy a token smart contract.");

                                            // VX-02: the apply credits the initial supply; the body's embedded
                                            // UID and MinterAddress must be the transaction's (a mismatched body
                                            // credited an attacker-chosen supply of an EXISTING token), and the
                                            // supply / decimals must be within documented bounds.
                                            var deployBody = SmartContractDeployBinding.ReadPayload(txData, dataReaderHeight).Data;
                                            var deployBindingError = SmartContractDeployBinding.Validate(deployBody, scUID, txRequest.FromAddress, isTokenDeploy: true, out var deployed);
                                            if (deployBindingError != null)
                                                return (txResult, deployBindingError);

                                            // A vault is made with Mint(), whatever its code calls: a deploy writes a token's name and
                                            // ticker into the contract's row, held to the lengths below.
                                            if ((blockHeight ?? (Globals.LastBlock?.Height ?? 0) + 1) >= Globals.ContractTextBoundHeight
                                                && deployed?.Features?.Any(f => f != null && f.FeatureName == FeatureName.TokenizationV2) == true)
                                                return (txResult, "A vBTC V2 vault is created with Mint(), not deployed as a token.");

                                            // From the path-audit height: the name and ticker are copied into every holder's account
                                            // document, and the deployer is credited a token account it must have room for (round 33).
                                            if ((blockHeight ?? (Globals.LastBlock?.Height ?? 0) + 1) >= Globals.PathAuditRulesHeight)
                                            {
                                                var deployedToken = deployed?.Features?.Where(f => f != null && f.FeatureName == FeatureName.Token)
                                                    .Select(f => f.FeatureFeatures).OfType<TokenFeature>().FirstOrDefault();
                                                if (deployedToken != null
                                                    && ((deployedToken.TokenName?.Length ?? 0) > LedgerIntegrityRules.MaxTokenNameLength
                                                        || (deployedToken.TokenTicker?.Length ?? 0) > LedgerIntegrityRules.MaxTokenTickerLength))
                                                    return (txResult, $"A token's name is at most {LedgerIntegrityRules.MaxTokenNameLength} characters and its ticker {LedgerIntegrityRules.MaxTokenTickerLength}.");
                                                if (deployedToken?.TokenSupply > 0 && LedgerIntegrityRules.TokenAccountRoom(txRequest.FromAddress, scUID, dataReaderHeight) is { } noRoom)
                                                    return (txResult, noRoom);
                                            }

                                            break;
                                        }

                                    case "TokenMint()":
                                        {
                                            var jobj = ConsensusData.ParseObject(txData, dataReaderHeight);
                                            var fromAddress = jobj["FromAddress"]?.ToObject<string?>();
                                            var amount = jobj["Amount"]?.ToObject<decimal?>();
                                            var scStateTreiRec = SmartContractStateTrei.GetSmartContractState(scUID);

                                            if (scStateTreiRec == null)
                                                return (txResult, "Could not find smart contract at state level.");

                                            if(fromAddress == null || amount == null)
                                                return (txResult, "Missing TX Data Fields.");

                                            if (txRequest.FromAddress != fromAddress)
                                                return (txResult, "From Addresses Do not match.");

                                            if (scStateTreiRec.TokenDetails == null)
                                                return (txResult, "Token details for this SC are null.");

                                            if(scStateTreiRec.TokenDetails.StartingSupply > 0.0M)
                                                return (txResult, "Token supply was not set to infinite.");

                                            if (scStateTreiRec.TokenDetails.ContractOwner != txRequest.FromAddress)
                                                return (txResult, "TX From address is not the owner of this Token SC.");

                                            if (!scStateTreiRec.TokenDetails.TokenMintable)
                                                return (txResult, "Minting not enabled on this contract");

                                            if (amount.Value < 1.0M)
                                                return (txResult, "You must mint at least 1 token.");

                                            var holderBalance = StateData.GetSpecificAccountStateTrei(fromAddress)?.TokenAccounts?.FirstOrDefault(x => x.SmartContractUID == scUID)?.Balance ?? 0M;
                                            if (LedgerIntegrityRules.TokenMintRefusal(scStateTreiRec.TokenDetails, amount.Value, holderBalance, blockHeight ?? (Globals.LastBlock?.Height ?? 0) + 1) is { } mintRefusal)
                                                return (txResult, mintRefusal);

                                            if (txRequest.ToAddress != "Token_Base")
                                                return (txResult, "To Address must be 'Token_Base'.");

                                            break;
                                        }

                                    case "TokenPause()":
                                        {
                                            var jobj = ConsensusData.ParseObject(txData, dataReaderHeight);
                                            var fromAddress = jobj["FromAddress"]?.ToObject<string?>();
                                            var pause = jobj["Pause"]?.ToObject<bool?>();

                                            var scStateTreiRec = SmartContractStateTrei.GetSmartContractState(scUID);

                                            if (scStateTreiRec == null)
                                                return (txResult, "Could not find smart contract at state level.");

                                            if(txRequest.FromAddress != fromAddress)
                                                return (txResult, "From Addresses Do not match.");

                                            if(scStateTreiRec.TokenDetails == null)
                                                return (txResult, "Token details for this SC are null.");

                                            if(scStateTreiRec.TokenDetails.ContractOwner != txRequest.FromAddress)
                                                return (txResult, "TX From address is not the owner of this Token SC.");

                                            if (txRequest.ToAddress != "Token_Base")
                                                return (txResult, "To Address must be 'Token_Base'.");

                                            break;
                                        }

                                    case "TokenContractOwnerChange()":
                                        {
                                            var jobj = ConsensusData.ParseObject(txData, dataReaderHeight);
                                            var fromAddress = jobj["FromAddress"]?.ToObject<string?>();
                                            var toAddress = jobj["ToAddress"]?.ToObject<string?>();

                                            var scStateTreiRec = SmartContractStateTrei.GetSmartContractState(scUID);

                                            if (scStateTreiRec == null)
                                                return (txResult, "Could not find smart contract at state level.");

                                            if (txRequest.FromAddress != fromAddress)
                                                return (txResult, "From Addresses Do not match.");

                                            if (scStateTreiRec.TokenDetails == null)
                                                return (txResult, "Token details for this SC are null.");

                                            if (scStateTreiRec.TokenDetails.ContractOwner != txRequest.FromAddress)
                                                return (txResult, "TX From address is not the owner of this Token SC.");

                                            if (scStateTreiRec.TokenDetails.IsPaused)
                                                return (txResult, "Contract is paused. NO TXs may go through.");

                                            if (scStateTreiRec.IsLocked)
                                                return (txResult, "You are attempting to transfer a Smart contract that is locked.");

                                            if (scStateTreiRec.NextOwner != null)
                                                return (txResult, "You are attempting to transfer a Smart contract that has a new owner assigned to it.");

                                            if (TokenOwnerChangeRefusal(txRequest, toAddress, blockHeight ?? ((Globals.LastBlock?.Height ?? 0) + 1)) is { } ownerChange)
                                                return (txResult, ownerChange);

                                            break;
                                        }

                                    case "TokenBanAddress()" :
                                        {
                                            var jobj = ConsensusData.ParseObject(txData, dataReaderHeight);
                                            var fromAddress = jobj["FromAddress"]?.ToObject<string?>();
                                            var banAddress = jobj["BanAddress"]?.ToObject<string?>();

                                            var scStateTreiRec = SmartContractStateTrei.GetSmartContractState(scUID);

                                            if (scStateTreiRec == null)
                                                return (txResult, "Could not find smart contract at state level.");

                                            if (txRequest.FromAddress != fromAddress)
                                                return (txResult, "From Addresses Do not match.");

                                            if (scStateTreiRec.TokenDetails == null)
                                                return (txResult, "Token details for this SC are null.");

                                            if (scStateTreiRec.TokenDetails.ContractOwner != txRequest.FromAddress)
                                                return (txResult, "TX From address is not the owner of this Token SC.");

                                            if (scStateTreiRec.TokenDetails.IsPaused)
                                                return (txResult, "Contract is paused. NO TXs may go through.");

                                            if (txRequest.ToAddress != "Token_Base")
                                                return (txResult, "To Address must be 'Token_Base'.");

                                            break;
                                        }

                                    case "TokenTransfer()" :
                                        {
                                            var jobj = ConsensusData.ParseObject(txData, dataReaderHeight);

                                            var fromAddress = jobj["FromAddress"]?.ToObject<string?>();
                                            var toAddress = jobj["ToAddress"]?.ToObject<string?>();
                                            var amount = jobj["Amount"]?.ToObject<decimal?>();

                                            if(amount == null || toAddress == null || fromAddress == null)
                                                return (txResult, $"TX Data was missing items.");

                                            // NEW-04: the apply debits the FromAddress named in the data, so it must be the signer
                                            // (anyone could move any holder's tokens), the credit goes to the transaction's
                                            // ToAddress, and a negative amount (which minted) is refused.
                                            var tokenTransferError = LedgerIntegrityRules.TokenTransfer(txRequest.FromAddress, txRequest.ToAddress, fromAddress, toAddress, amount, blockHeight ?? ((Globals.LastBlock?.Height ?? 0) + 1))
                                                ?? LedgerIntegrityRules.TokenTransferResolvesToSender(fromAddress, toAddress);
                                            if (tokenTransferError != null)
                                                return (txResult, tokenTransferError);

                                            var stateAccount = StateData.GetSpecificAccountStateTrei(fromAddress);
                                            var scStateTreiRec = SmartContractStateTrei.GetSmartContractState(scUID);

                                            if (scStateTreiRec == null)
                                                return (txResult, "Could not find smart contract at state level.");

                                            if (stateAccount == null)
                                                return (txResult, "Could not find account at state level.");

                                            if(scStateTreiRec.KeyRevealed)
                                                return (txResult, "Key has been revealed. This token may no longer be transferred.");

                                            var tokenDetails = scStateTreiRec.TokenDetails;

                                            if(tokenDetails == null)
                                                return (txResult, "Could not find token details for contract at state level.");

                                            if(tokenDetails.IsPaused)
                                                return (txResult, "Contract is paused. NO TXs may go through.");

                                            if(tokenDetails.AddressBlackList?.Count > 0)
                                            {
                                                if(tokenDetails.AddressBlackList.Exists(x => x == txRequest.FromAddress))
                                                    return (txResult, "This address has been blacklisted and may no longer perform transfers.");
                                            }

                                            var tokenAccounts = stateAccount.TokenAccounts;

                                            if(tokenAccounts?.Count == 0)
                                                return (txResult, "Could not find token accounts for account at state level.");

                                            var tokenAccount = tokenAccounts?.Where(x => x.SmartContractUID == scUID).FirstOrDefault();

                                            if(tokenAccount == null)
                                                return (txResult, "No tokens exist for this account at state level.");

                                            if(tokenAccount.Balance < amount.Value)
                                                return (txResult, "Insufficient Balance.");

                                            var decimalsUsed = BitConverter.GetBytes(decimal.GetBits(amount.Value)[3])[2];

                                            if(decimalsUsed > tokenDetails.DecimalPlaces)
                                                return (txResult, $"Too many decimals used. Amount used: {decimalsUsed} - Amount Allowed: {tokenDetails.DecimalPlaces}.");

                                            break;
                                        }

                                    case "TokenBurn()":
                                        {
                                            var jobj = ConsensusData.ParseObject(txData, dataReaderHeight);

                                            var fromAddress = jobj["FromAddress"]?.ToObject<string?>();
                                            var amount = jobj["Amount"]?.ToObject<decimal?>();

                                            if (amount == null ||fromAddress == null)
                                                return (txResult, $"TX Data was missing items.");

                                            // NEW-04: burn debits the data's FromAddress (must be the signer); a negative amount minted.
                                            var tokenBurnError = LedgerIntegrityRules.TokenBurn(txRequest.FromAddress, fromAddress, amount);
                                            if (tokenBurnError != null)
                                                return (txResult, tokenBurnError);

                                            var stateAccount = StateData.GetSpecificAccountStateTrei(fromAddress);
                                            var scStateTreiRec = SmartContractStateTrei.GetSmartContractState(scUID);

                                            if (scStateTreiRec == null)
                                                return (txResult, "Could not find smart contract at state level.");

                                            if (stateAccount == null)
                                                return (txResult, "Could not find account at state level.");

                                            var tokenDetails = scStateTreiRec.TokenDetails;

                                            if (tokenDetails == null)
                                                return (txResult, "Could not find token details for contract at state level.");

                                            if (tokenDetails.IsPaused)
                                                return (txResult, "Contract is paused. NO TXs may go through.");

                                            var tokenAccounts = stateAccount.TokenAccounts;

                                            if (tokenAccounts?.Count == 0)
                                                return (txResult, "Could not find token accounts for account at state level.");

                                            var tokenAccount = tokenAccounts?.Where(x => x.SmartContractUID == scUID).FirstOrDefault();

                                            if (tokenAccount == null)
                                                return (txResult, "No tokens exist for this account at state level.");

                                            if (!scStateTreiRec.TokenDetails.TokenBurnable)
                                                return (txResult, "Burning not enabled on this contract");

                                            if (tokenAccount.Balance < amount.Value)
                                                return (txResult, "Insufficient Balance.");

                                            var decimalsUsed = BitConverter.GetBytes(decimal.GetBits(amount.Value)[3])[2];

                                            if (decimalsUsed > tokenDetails.DecimalPlaces)
                                                return (txResult, $"Too many decimals used. Amount used: {decimalsUsed} - Amount Allowed: {tokenDetails.DecimalPlaces}.");

                                            if (txRequest.ToAddress != "Token_Base")
                                                return (txResult, "To Address must be 'Token_Base'.");

                                            break;
                                        }

                                    case "TokenVoteTopicCreate()":
                                        {
                                            var jobj = ConsensusData.ParseObject(txData, dataReaderHeight);
                                            var fromAddress = jobj["FromAddress"]?.ToObject<string?>();

                                            var scStateTreiRec = SmartContractStateTrei.GetSmartContractState(scUID);

                                            if (scStateTreiRec == null)
                                                return (txResult, "Could not find smart contract at state level.");

                                            if (txRequest.FromAddress != fromAddress)
                                                return (txResult, "From Addresses Do not match.");

                                            if (scStateTreiRec.TokenDetails == null)
                                                return (txResult, "Token details for this SC are null.");

                                            if (scStateTreiRec.TokenDetails.ContractOwner != txRequest.FromAddress)
                                                return (txResult, "TX From address is not the owner of this Token SC.");

                                            if (scStateTreiRec.TokenDetails.IsPaused)
                                                return (txResult, "Contract is paused. NO TXs may go through.");

                                            if (!scStateTreiRec.TokenDetails.TokenVoting)
                                                return (txResult, "Voting not enabled on this contract");

                                            break;
                                        }

                                    case "TokenVoteTopicCast()":
                                        {
                                            var jobj = ConsensusData.ParseObject(txData, dataReaderHeight);

                                            var fromAddress = jobj["FromAddress"]?.ToObject<string?>();
                                            var topicUID = jobj["TopicUID"]?.ToObject<string?>();
                                            var voteType = jobj["VoteType"]?.ToObject<VoteType?>();

                                            if (string.IsNullOrEmpty(topicUID))
                                                return (txResult, "TopicUID cannot be null");

                                            // NEW-04: the vote is recorded for the data's FromAddress, so it must be the signer
                                            // (anyone could cast any holder's vote).
                                            var tokenVoteError = LedgerIntegrityRules.TokenVoteCast(txRequest.FromAddress, fromAddress);
                                            if (tokenVoteError != null)
                                                return (txResult, tokenVoteError);

                                            var stateAccount = StateData.GetSpecificAccountStateTrei(fromAddress);
                                            var scStateTreiRec = SmartContractStateTrei.GetSmartContractState(scUID);

                                            if (scStateTreiRec == null)
                                                return (txResult, "Could not find smart contract at state level.");

                                            if (stateAccount == null)
                                                return (txResult, "Could not find account at state level.");

                                            var tokenDetails = scStateTreiRec.TokenDetails;

                                            if (tokenDetails == null)
                                                return (txResult, "Could not find token details for contract at state level.");

                                            if (tokenDetails.IsPaused)
                                                return (txResult, "Contract is paused. NO TXs may go through.");

                                            if (tokenDetails.AddressBlackList?.Count > 0)
                                            {
                                                if (tokenDetails.AddressBlackList.Exists(x => x == txRequest.FromAddress))
                                                    return (txResult, "This address has been blacklisted and may no longer perform transfers.");
                                            }

                                            var topic = tokenDetails.TokenTopicList?.Where(x => x.TopicUID == topicUID).FirstOrDefault();

                                            if (topic == null)
                                                return (txResult, "Topic was not found.");

                                            var tokenAccounts = stateAccount.TokenAccounts;

                                            if (tokenAccounts?.Count == 0)
                                                return (txResult, "Could not find token accounts for account at state level.");

                                            var tokenAccount = tokenAccounts?.Where(x => x.SmartContractUID == scUID).FirstOrDefault();

                                            if (tokenAccount == null)
                                                return (txResult, "No tokens exist for this account at state level.");

                                            if (tokenAccount.Balance < topic.MinimumVoteRequirement)
                                                return (txResult, "Insufficient Balance to cast a vote.");

                                            var voteExist = TokenVote.CheckSpecificAddressTokenVoteOnTopic(fromAddress, topicUID);

                                            if(voteExist)
                                                return (txResult, "Token Holder has already voted.");

                                            // A block carries one vote per holder and topic (LedgerIntegrityRules.RegisterNftStepInBlock):
                                            // at admission a second one waiting in the pool is refused.
                                            if (blockHeight == null && !blockDownloads && !blockVerify
                                                && (Globals.LastBlock?.Height ?? 0) + 1 >= Globals.VoteTopicRulesHeight
                                                && LedgerIntegrityRules.TokenVoteKey(txRequest, dataReaderHeight) is { } voteKey
                                                && TransactionData.WaitingTokenVoteKeys(txRequest).Contains(voteKey))
                                                return (txResult, $"{LedgerIntegrityRules.TokenVotedTwiceInBlock}: this holder's vote on this topic is already pending.");

                                            break;
                                        }
                                    case "Update()":
                                        {
                                            var scStateTreiRec = SmartContractStateTrei.GetSmartContractState(scUID);
                                            if (scStateTreiRec != null)
                                            {
                                                if (txRequest.FromAddress != scStateTreiRec.OwnerAddress)
                                                    return (txResult, "You are attempting to update a SC you don't own.");

                                                if (scStateTreiRec.IsLocked)
                                                    return (txResult, "You are attempting to update a SC that is locked.");

                                                if (scStateTreiRec.NextOwner != null)
                                                    return (txResult, "You are attempting to update a SC that has a new owner assigned to it.");
                                            }
                                            else
                                            {
                                                return (txResult, "SC does not exist.");
                                            }

                                            break;
                                        }
                                    case "Transfer()":
                                        {
                                            var toAddress = (string?)scData["ToAddress"];
                                            var scStateTreiRec = SmartContractStateTrei.GetSmartContractState(scUID);
                                            if (scStateTreiRec != null)
                                            {
                                                if (txRequest.FromAddress != scStateTreiRec.OwnerAddress)
                                                    return (txResult, "You are attempting to transfer a Smart contract you don't own.");
                                                
                                                if(scStateTreiRec.IsLocked)
                                                    return (txResult, "You are attempting to transfer a Smart contract that is locked.");
                                                
                                                if(scStateTreiRec.NextOwner != null)
                                                    return (txResult, "You are attempting to transfer a Smart contract that has a new owner assigned to it.");

                                                if(scStateTreiRec.IsToken != null && scStateTreiRec.IsToken.Value == true)
                                                    return (txResult, "You are attempting to transfer a Token Smart contract, which is not allowed.");
                                            }
                                            else
                                            {
                                                return (txResult, "SC does not exist.");
                                            }

                                            break;
                                        }

                                    case "Burn()":
                                        {
                                            if (txRequest.FromAddress.StartsWith("xRBX"))
                                                return (txResult, "A reserve account may not burn a smart contract.");

                                            var scStateTreiRec = SmartContractStateTrei.GetSmartContractState(scUID);
                                            if (scStateTreiRec != null)
                                            {
                                                if (scStateTreiRec.IsLocked)
                                                    return (txResult, "You are attempting to burn a Smart contract that is locked.");

                                                if (txRequest.FromAddress != scStateTreiRec.OwnerAddress)
                                                {
                                                    return (txResult, "You are attempting to burn a Smart contract you don't own.");
                                                }
                                                if (scStateTreiRec.IsToken != null && scStateTreiRec.IsToken.Value == true)
                                                    return (txResult, "You are attempting to burn a Token Smart contract, which is not allowed.");
                                            }
                                            else
                                            {
                                                return (txResult, "SC does not exist.");
                                            }

                                            break;
                                        }
                                    case "Evolve()":
                                        {
                                            if (txRequest.FromAddress.StartsWith("xRBX"))
                                                return (txResult, "A reserve account may not evolve a smart contract.");

                                            var scStateTreiRec = SmartContractStateTrei.GetSmartContractState(scUID);
                                            if (scStateTreiRec != null)
                                            {
                                                if (scStateTreiRec.IsLocked)
                                                    return (txResult, "You are attempting to evolve a Smart contract that is locked.");

                                                if (txRequest.FromAddress != scStateTreiRec.MinterAddress)
                                                {
                                                    return (txResult, "You are attempting to evolve a Smart contract you don't own.");
                                                }
                                                if (txRequest.ToAddress != scStateTreiRec.OwnerAddress)
                                                {
                                                    return (txResult, "You are attempting to evolve a Smart contract you don't own.");
                                                }
                                            }
                                            else if ((blockHeight ?? ((Globals.LastBlock?.Height ?? 0) + 1)) >= Globals.SaleCompleteContractRulesHeight)
                                            {
                                                return (txResult, "SC does not exist."); // fund-loss audit item 2: no missing else
                                            }
                                            //Run the Trillium REPL To ensure new state is valid again.
                                            break;
                                        }
                                    case "Devolve()":
                                        {
                                            if (txRequest.FromAddress.StartsWith("xRBX"))
                                                return (txResult, "A reserve account may not devolve a smart contract.");

                                            var scStateTreiRec = SmartContractStateTrei.GetSmartContractState(scUID);
                                            if (scStateTreiRec != null)
                                            {
                                                if (scStateTreiRec.IsLocked)
                                                    return (txResult, "You are attempting to devolve a Smart contract that is locked.");

                                                if (txRequest.FromAddress != scStateTreiRec.MinterAddress)
                                                {
                                                    return (txResult, "You are attempting to devolve a Smart contract you don't own.");
                                                }
                                                if (txRequest.ToAddress != scStateTreiRec.OwnerAddress)
                                                {
                                                    return (txResult, "You are attempting to devolve a Smart contract you don't own.");
                                                }
                                            }
                                            else if ((blockHeight ?? ((Globals.LastBlock?.Height ?? 0) + 1)) >= Globals.SaleCompleteContractRulesHeight)
                                            {
                                                return (txResult, "SC does not exist."); // fund-loss audit item 2: no missing else
                                            }
                                            //Run the Trillium REPL To ensure new state is valid again.
                                            break;
                                        }
                                    case "ChangeEvolveStateSpecific()":
                                        {
                                            if (txRequest.FromAddress.StartsWith("xRBX"))
                                                return (txResult, "A reserve account may not evolve/devolve a smart contract.");

                                            var scStateTreiRec = SmartContractStateTrei.GetSmartContractState(scUID);
                                            if (scStateTreiRec != null)
                                            {
                                                if (scStateTreiRec.IsLocked)
                                                    return (txResult, "You are attempting to evolve/devolve a Smart contract that is locked.");

                                                if (txRequest.FromAddress != scStateTreiRec.MinterAddress)
                                                {
                                                    return (txResult, "You are attempting to devolve/evolve a Smart contract you don't own.");
                                                }
                                                if (txRequest.ToAddress != scStateTreiRec.OwnerAddress)
                                                {
                                                    return (txResult, "You are attempting to devolve/evolve a Smart contract you don't own.");
                                                }
                                            }
                                            else if (blockHeight == null || blockHeight >= Globals.EvolveSpecificNeedsContractHeight)
                                            {
                                                return (txResult, "SC does not exist."); // no stored contract, no owner to check
                                            }
                                            //Run the Trillium REPL To ensure new state is valid again.
                                            break;
                                        }

                                    case "TransferCoin()":
                                        {
                                            // Reserve accounts are vBTC V2-only: legacy V1 coin moves have no
                                            // reserve lifecycle (no deferred apply/callback), so deny both directions.
                                            if (txRequest.FromAddress.StartsWith("xRBX") || txRequest.ToAddress.StartsWith("xRBX"))
                                                return (txResult, "Reserve accounts cannot send or receive legacy vBTC (V1). Use vBTC V2 transfers.");

                                            var amountVal = (decimal?)scData["Amount"];
                                            if(!amountVal.HasValue)
                                                return (txResult, "No amount specified.");

                                            var amount = amountVal.Value;

                                            // NEW-05: legacy V1 had no positive-amount rule; a negative amount wrote a +amount row
                                            // to the recipient (minting V1 vBTC).
                                            var v1AmountError = LedgerIntegrityRules.V1TransferAmount(amountVal);
                                            if (v1AmountError != null)
                                                return (txResult, v1AmountError);

                                            var scStateTreiRec = SmartContractStateTrei.GetSmartContractState(scUID);
                                            // NEW-05: a transfer on a contract that does not exist used to pass untouched.
                                            if (scStateTreiRec == null)
                                                return (txResult, $"Smart contract not found: {scUID}");
                                            {
                                                bool isOwner = false;
                                                if (txRequest.FromAddress == scStateTreiRec.OwnerAddress)
                                                {
                                                    isOwner = true;
                                                    if (scStateTreiRec.IsLocked)
                                                        return (txResult, "You cannot perform any actions on a Smart contract that is locked.");

                                                }

                                                

                                                // The contract as the chain holds it, read on every node alike: never this wallet's own copy,
                                                // which a node may hold, not hold, or hold without its texts.
                                                var sc = SmartContractMain.GenerateSmartContractInMemory(scStateTreiRec.ContractData);
                                                if (sc == null)
                                                    return (txResult, $"Failed to generate Smart Contract Data: {scUID}");

                                                if (sc == null)
                                                    return (txResult, $"Failed to find Smart Contract Data: {scUID}");

                                                if (sc.Features == null)
                                                    return (txResult, $"Contract has no features: {scUID}");

                                                var tknzFeature = sc.Features.Where(x => x.FeatureName == FeatureName.Tokenization).Select(x => x.FeatureFeatures).FirstOrDefault();

                                                if (tknzFeature == null)
                                                    return (txResult, $"Contract missing a tokenization feature: {scUID}");

                                                var tknz = (TokenizationFeature)tknzFeature;

                                                if (tknz == null)
                                                    return (txResult, $"Token feature error: {scUID}");

                                                // NEW-05: a non-owner's balance is its ledger sum — zero when it has no rows. The check
                                                // ran only when rows existed, so a sender with none could send any amount (minting).
                                                if (!isOwner)
                                                {
                                                    var balance = VerifiedXCore.Bitcoin.Attestation.VaultLedgerStore.Balance(scStateTreiRec, txRequest.FromAddress);

                                                    if (balance < amount)
                                                        return (txResult, $"Insufficient Balance. Current Balance: {balance}");
                                                }
                                            }

                                            break;
                                        }

                                    case "TransferCoinMulti()":
                                        {
                                            // Reserve accounts are vBTC V2-only (see TransferCoin() above).
                                            if (txRequest.FromAddress.StartsWith("xRBX") || txRequest.ToAddress.StartsWith("xRBX"))
                                                return (txResult, "Reserve accounts cannot send or receive legacy vBTC (V1). Use vBTC V2 transfers.");

                                            var jobj = ConsensusData.ParseObjectNoDates(txData, dataReaderHeight);
                                            var signatureInput = jobj["SignatureInput"]?.ToObject<string?>();
                                            var amount = jobj["Amount"]?.ToObject<decimal?>();
                                            var inputs = jobj["Inputs"]?.ToObject<List<VBTCTransferInput>?>();

                                            if (string.IsNullOrEmpty(signatureInput))
                                                return (txResult, "No signature Input specified.");

                                            if (!amount.HasValue)
                                                return (txResult, "Amount has no value.");

                                            if (inputs == null)
                                                return (txResult, "No vBTC inputs specified.");

                                            if (!inputs.Any())
                                                return (txResult, "No vBTC inputs specified.");

                                            if(inputs.Exists(x => x.Signature == null))
                                                return (txResult, "One or more inputs missing signature.");

                                            if(inputs.Exists(x => x.FromAddress == null))
                                                return (txResult, "One or more inputs missing from address.");

                                            if(Globals.MemMutliTransfers.ContainsKey(signatureInput))
                                                return (txResult, "This signature input has already been used.");

                                            foreach (var input in  inputs)
                                            {
                                                if(input.FromAddress == null || input.Signature == null)
                                                    return (txResult, "Missing signature/from address in inputs.");

                                                if (input.FromAddress.StartsWith("xRBX"))
                                                    return (txResult, "Reserve accounts cannot send legacy vBTC (V1). Use vBTC V2 transfers.");

                                                // NEW-05: the input's signature was computed and never used, so any holder's
                                                // balance could be spent by naming them as an input. It must verify, and the
                                                // input amount must be positive.
                                                var v1InputError = LedgerIntegrityRules.V1TransferMultiInput(input, signatureInput, txRequest.ToAddress, txRequest.FromAddress);
                                                if (v1InputError != null)
                                                    return (txResult, v1InputError);

                                                var scStateTreiRec = SmartContractStateTrei.GetSmartContractState(input.SCUID);
                                                if (scStateTreiRec == null)
                                                    return (txResult, $"Smart contract not found: {input.SCUID}");
                                                {
                                                    bool isOwner = false;
                                                    if (input.FromAddress == scStateTreiRec.OwnerAddress)
                                                    {
                                                        isOwner = true;
                                                        if (scStateTreiRec.IsLocked)
                                                            return (txResult, "You cannot perform any actions on a Smart contract that is locked.");

                                                    }

                                                    // The chain's contract on every node, as for TransferCoin() above.
                                                    var sc = SmartContractMain.GenerateSmartContractInMemory(scStateTreiRec.ContractData);
                                                    if (sc == null)
                                                        return (txResult, $"Failed to generate Smart Contract Data: {input.SCUID}");

                                                    if (sc == null)
                                                        return (txResult, $"Failed to find Smart Contract Data: {input.SCUID}");

                                                    if (sc.Features == null)
                                                        return (txResult, $"Contract has no features: {input.SCUID}");

                                                    var tknzFeature = sc.Features.Where(x => x.FeatureName == FeatureName.Tokenization).Select(x => x.FeatureFeatures).FirstOrDefault();

                                                    if (tknzFeature == null)
                                                        return (txResult, $"Contract missing a tokenization feature: {input.SCUID}");

                                                    var tknz = (TokenizationFeature)tknzFeature;

                                                    if (tknz == null)
                                                        return (txResult, $"Token feature error: {input.SCUID}");

                                                    // NEW-05: zero balance when the input holder has no ledger rows (see TransferCoin()).
                                                    if (!isOwner)
                                                    {
                                                        var balance = VerifiedXCore.Bitcoin.Attestation.VaultLedgerStore.Balance(scStateTreiRec, input.FromAddress);

                                                        if (balance < input.Amount)
                                                            return (txResult, $"Insufficient Balance. Current Balance: {balance}");
                                                    }
                                                }
                                            }

                                            break;
                                        }

                                    case "TokenizedWithdrawalRequest()" :
                                        {
                                            var jobj = ConsensusData.ParseObjectNoDates(txData, dataReaderHeight);
                                            var tw = jobj["TokenizedWithdrawal"]?.ToObject<TokenizedWithdrawals?>();

                                            if(tw == null)
                                                return (txResult, $"Tokenized Withdrawal was null.");

                                            // Reserve-held vBTC is locked. The holder here is tw.RequestorAddress —
                                            // tx.FromAddress is the lead arbiter, so the reserve whitelist never
                                            // sees the holder; deny explicitly.
                                            if (tw.RequestorAddress != null && tw.RequestorAddress.StartsWith("xRBX"))
                                                return (txResult, "Reserve accounts cannot request BTC withdrawals.");

                                            // ===== HARD CONSENSUS RULE: Only designated lead arbiter may create withdrawal request =====
                                            // This prevents race conditions where multiple arbiters create duplicate requests
                                            if(Globals.LastBlock.Height > Globals.TXHeightRule5)
                                            {
                                                var activeArbiters = Utilities.ArbiterUtility.GetActiveArbiters();

                                                if (!activeArbiters.Any())
                                                {
                                                    return (txResult, $"Could not determine lead arbiter. No active arbiters available.");
                                                }

                                                // Use helper method to check if this is the lead arbiter
                                                var leadArbiter = Utilities.ArbiterUtility.SelectLeadArbiter(tw.OriginalUniqueId, scUID, activeArbiters);

                                                if (leadArbiter is null)
                                                {
                                                    return (txResult, $"Could not determine lead arbiter. Selection returned null.");
                                                }

                                                // Extract address to local variable after null check
                                                var leadArbiterAddress = leadArbiter!.SigningAddress;

                                                if (txRequest.FromAddress != leadArbiterAddress)
                                                {
                                                    return (txResult, $"Withdrawal request must come from designated lead arbiter: {leadArbiterAddress}. Received from: {txRequest.FromAddress}");
                                                }

                                                // ===== MEMPOOL DEDUPLICATION (ADDITIONAL SAFETY CHECK) =====
                                                // Even with lead arbiter rule, check for duplicates as additional safety measure
                                                // NEW-08 (follow-up): mempool admission only (the lead-arbiter rule above is the consensus rule).
                                                var mempool = TransactionData.GetPool();
                                                var duplicateInMempool = (blockVerify || blockDownloads) ? new List<Transaction>() : mempool.Query().Where(x =>
                                                    x.TransactionType == TransactionType.TKNZ_WD_ARB &&
                                                    x.Hash != txRequest.Hash
                                                ).ToList();

                                                if (duplicateInMempool.Any())
                                                {
                                                    foreach (var existingTx in duplicateInMempool)
                                                    {
                                                        try
                                                        {
                                                            var existingData = ConsensusData.ParseObjectNoDates(existingTx.Data, dataReaderHeight);
                                                            var existingTW = existingData["TokenizedWithdrawal"]?.ToObject<TokenizedWithdrawals?>();

                                                            if (existingTW != null &&
                                                                existingTW.OriginalUniqueId == tw.OriginalUniqueId &&
                                                                existingTW.RequestorAddress == tw.RequestorAddress &&
                                                                existingTW.SmartContractUID == tw.SmartContractUID)
                                                            {
                                                                // Duplicate found - reject this one
                                                                return (txResult, $"Duplicate withdrawal request already exists in mempool. TX Hash: {existingTx.Hash}");
                                                            }
                                                        }
                                                        catch { }
                                                    }
                                                }

                                                var sigCheck = SignatureService.VerifySignature(tw.RequestorAddress, $"{tw.RequestorAddress}.{tw.OriginalRequestTime}.{tw.OriginalUniqueId}", tw.OriginalSignature);

                                                if (!sigCheck)
                                                    return (txResult, $"Signature Check Failed.");

                                                var twCheck = TokenizedWithdrawals.GetTokenizedRecord(tw.RequestorAddress, tw.OriginalUniqueId, tw.SmartContractUID);

                                                if (twCheck != null)
                                                {
                                                    if (twCheck.IsCompleted)
                                                        return (txResult, $"TW is already complete.");
                                                }

                                                // ===== PREVENT MULTIPLE PENDING WITHDRAWALS =====
                                                // Security: Ensure user completes existing withdrawal before starting a new one
                                                var hasIncomplete = TokenizedWithdrawals.IncompleteRequestCheck(tw.RequestorAddress, tw.SmartContractUID);
                                                if (hasIncomplete == true)
                                                {
                                                    return (txResult, $"You have an incomplete withdrawal for this token. Please complete it before requesting a new one.");
                                                }
                                            }
                                            

                                            if(txRequest.Amount > 0.0M)
                                                return (txResult, $"Amount not allowed in here.");

                                            if (txRequest.TransactionType != TransactionType.TKNZ_WD_ARB)
                                                return (txResult, $"Incorrect transaction type selected.");

                                            if(txRequest.ToAddress != tw.RequestorAddress)
                                                return (txResult, $"Request sent to incorrect address.");

                                            break;
                                        }

                                    case "TokenizedWithdrawalComplete()":
                                        {
                                            var jobj = ConsensusData.ParseObjectNoDates(txData, dataReaderHeight);
                                            var uniqueId = jobj["UniqueId"]?.ToObject<string?>();
                                            var txHash = jobj["TransactionHash"]?.ToObject<string?>();

                                            if (txRequest.ToAddress != "TW_Base")
                                                return (txResult, $"Incorrect To Address.");

                                            if(uniqueId == null)
                                                return (txResult, $"Unique ID cannot be null.");

                                            if(scUID == null)
                                                return (txResult, $"SmartContractUID cannot be null.");

                                            if (txHash == null)
                                                return (txResult, $"Transaction Hash cannot be null.");

                                            if (txRequest.TransactionType != TransactionType.TKNZ_WD_OWNER)
                                                return (txResult, $"Incorrect transaction type selected.");

                                            if(!twSkipVerify)
                                            {
                                                var twCheck = TokenizedWithdrawals.GetTokenizedRecord(txRequest.FromAddress, uniqueId, scUID);

                                                if (twCheck == null)
                                                    return (txResult, $"There is no matching Request for UniqueId : {uniqueId} and SCUID: {scUID}");

                                                if (twCheck.IsCompleted)
                                                    return (txResult, $"Cannot attempt to complete an already completed withdrawal");

                                                if (txRequest.FromAddress != twCheck.RequestorAddress)
                                                    return (txResult, $"You are not the originator of this withdrawal.");
                                            }
                                            
                                            break;
                                        }

                                    case "TransferVBTC()":
                                    case "TransferVBTCMulti()":
                                        {
                                            // These legacy-named functions dispatch in StateData (:306-311) to ledger
                                            // writers with NO balance check, against the shared tokenization ledger
                                            // that V2 balances live in — an unvalidated mint/exit path. No wallet
                                            // emits them (VBTCService emits TransferVBTCV2() only); reject outright.
                                            return (txResult, "Deprecated vBTC transfer function. Use vBTC V2 transfers.");
                                        }

                                    case "TransferVBTCV2()":
                                        {
                                            // FIND-006 FIX: Validate vBTC V2 transfers when called through function dispatcher
                                            var jobj = ConsensusData.ParseObject(txData, dataReaderHeight);
                                            var fromAddress = jobj["FromAddress"]?.ToObject<string?>();
                                            var toAddress = jobj["ToAddress"]?.ToObject<string?>();
                                            var amount = jobj["Amount"]?.ToObject<decimal?>();

                                            if (string.IsNullOrEmpty(scUID))
                                                return (txResult, "ContractUID cannot be null.");

                                            if (string.IsNullOrEmpty(fromAddress))
                                                return (txResult, "FromAddress cannot be null.");

                                            if (string.IsNullOrEmpty(toAddress))
                                                return (txResult, "ToAddress cannot be null.");

                                            // FIND-006 FIX #1: Bind sender - tx.Data.FromAddress MUST match tx.FromAddress
                                            if (txRequest.FromAddress != fromAddress)
                                                return (txResult, "From address in data must match transaction FromAddress.");

                                            // The apply credits tx.ToAddress; from VbtcEnvelopeRulesHeight Data names the same
                                            // recipient, as the typed transfer requires, so every reader agrees who was paid.
                                            if ((blockHeight ?? (Globals.LastBlock.Height + 1)) >= Globals.VbtcEnvelopeRulesHeight && txRequest.ToAddress != toAddress)
                                                return (txResult, "To address in data must match transaction ToAddress.");

                                            // Reserve moves must use the typed VBTC_V2_TRANSFER path where the
                                            // reserve lifecycle (unlock time, deferred apply, callback) is enforced —
                                            // this envelope path would move the ledger immediately.
                                            if (txRequest.FromAddress.StartsWith("xRBX"))
                                                return (txResult, "Reserve accounts must use the typed vBTC V2 transfer transaction.");

                                            // FIND-006 FIX #2: Validate amount is positive
                                            // VX-01 (follow-up): same amount rule as VBTC_V2_TRANSFER (> 0, at most 8 decimals).
                                            var fnAmountError = Bitcoin.Services.VBTCService.GetVbtcAmountError(amount, "vBTC V2 transfer");
                                            if (fnAmountError != null)
                                                return (txResult, fnAmountError);

                                            // Balance validation for both owner and non-owner:
                                            // - Owner: query ElectrumX for deposit address balance + ledger balance
                                            // - Non-owner: check ledger balance from tokenization TXes
                                            var scStateTreiRec = SmartContractStateTrei.GetSmartContractState(scUID);
                                            // VX-01 (follow-up): this function path moves vBTC V2 ledger balances like VBTC_V2_TRANSFER, so
                                            // it needs the same contract-type check, and a missing contract is refused (it passed untouched).
                                            if (scStateTreiRec == null)
                                                return (txResult, $"Smart contract not found: {scUID}");
                                            if (!Bitcoin.Services.VBTCService.IsVbtcV2Contract(scStateTreiRec))
                                                return (txResult, $"Target contract {scUID} is not a vBTC V2 contract.");
                                            {
                                                bool isOwner = fromAddress == scStateTreiRec.OwnerAddress;

                                                decimal ledgerBalance = 0M;
                                                ledgerBalance = VerifiedXCore.Bitcoin.Attestation.VaultLedgerStore.Balance(scStateTreiRec, fromAddress);

                                                if (isOwner)
                                                {
                                                    // Owner ledger: full sum + completed-withdrawal add-back. Transfer debits and
                                                    // bridge locks stay debited; only withdrawal burns (already reflected in the
                                                    // ElectrumX deposit balance) are cancelled out.
                                                    ledgerBalance = Bitcoin.Services.VBTCService.GetOwnerLedgerBalance(scStateTreiRec, fromAddress, blockHeight ?? Bitcoin.Services.VBTCService.NextBlockHeight);

                                                    // Owner: deposit address balance (Electrum, never for mined blocks) plus ledger.
                                                    var deposit = await VbtcOwnerDeposit.CheckAsync(() => Bitcoin.Services.VBTCService.ResolveDepositAddress(scStateTreiRec, null),
                                                        amount.Value - ledgerBalance, blockDownloads, blockVerify, scStateTreiRec.SmartContractUID, blockHeight ?? Bitcoin.Services.VBTCService.NextBlockHeight); // fund-loss audit item 8
                                                    if (deposit.Status == OwnerDepositStatus.Unverifiable)
                                                        return (txResult, VbtcOwnerDeposit.UnverifiableReason);
                                                    decimal depositBalance = deposit.DepositBalance;

                                                    decimal ownerBalance = depositBalance + ledgerBalance;
                                                    if (ownerBalance < amount.Value && deposit.Status != OwnerDepositStatus.Trusted)
                                                    {
                                                        // At/after VbtcLegacyTransferBypassFixHeight this legacy dispatcher path
                                                        // gets the same trust-the-crafter bypass as VBTC_V2_TRANSFER: ElectrumX is
                                                        // skipped under blockVerify (depositBalance stays 0), so without the bypass
                                                        // the owner formula was enforced on the ledger alone at block acceptance —
                                                        // rejecting blocks whose crafter verified the deposit live, and turning any
                                                        // local withdrawal-store divergence into block rejections.
                                                        var legacyBypassHeight = blockHeight ?? Globals.LastBlock?.Height ?? 0;
                                                        if (VbtcOwnerDeposit.LeftToTheProducer(deposit, blockVerify) && legacyBypassHeight >= Globals.VbtcLegacyTransferBypassFixHeight)
                                                        {
                                                            // Trust the block crafter's ElectrumX verification
                                                        }
                                                        else
                                                        {
                                                            return (txResult, $"Insufficient vBTC balance (owner). Available: {ownerBalance} (deposit: {depositBalance}, ledger: {ledgerBalance}), Requested: {amount.Value}");
                                                        }
                                                    }
                                                }
                                                else
                                                {
                                                    // Non-owner: just ledger balance
                                                    if (ledgerBalance < amount.Value)
                                                        return (txResult, $"Insufficient vBTC balance. Available: {ledgerBalance}, Requested: {amount.Value}");

                                                    if (!VerifiedXCore.Bitcoin.Attestation.VaultLedgerStore.HasRows(scStateTreiRec))
                                                        return (txResult, $"No vBTC balance found for {fromAddress} in contract {scUID}.");
                                                }
                                            }

                                            break;
                                        }

                                    default:
                                        break;
                                }
                            }
                        }
                        else
                        {
                            return (txResult, $"TX Data cannot be null for transaction type: {txRequest.TransactionType}");
                        }
                    }
                    catch { return (txResult, $"TX Could not be parsed. TX Hash: {txRequest.Hash}"); }
                    
                }

                if(txRequest.TransactionType == TransactionType.NFT_SALE)
                {
                    var txData = txRequest.Data;
                    try
                    {
                        var jobj = ConsensusData.ParseObjectNoDates(txData, dataReaderHeight);
                        var function = (string?)jobj["Function"];
                        if (function == null)
                            return (txResult, "SC Function cannot be null.");

                        if (txRequest.ToAddress.StartsWith("xRBX") || txRequest.FromAddress.StartsWith("xRBX"))
                            return (txResult, "You cannot perform a sale with a Reserve Account.");

                        var mempool = TransactionData.GetPool();

                        if(function == "Sale_Cancel()")
                        {
                            var scUID = jobj["ContractUID"]?.ToObject<string?>();
                            var keySign = jobj["KeySign"]?.ToObject<string?>();

                            if(keySign == null)
                                return (txResult, "Keysign cannot be null.");

                            if (scUID == null)
                                return (txResult, "SCUID cannot be null.");

                            // NEW-08 (follow-up): MEMPOOL ADMISSION ONLY - at block verification this node's own mempool decided
                            // whether a block was accepted (possible split).
                            var mempoolList = (blockVerify || blockDownloads) ? new List<Transaction>() : mempool.Query().Where(x =>
                            x.FromAddress == txRequest.FromAddress &&
                            x.Hash != txRequest.Hash &&
                            (x.TransactionType == TransactionType.NFT_SALE ||
                            x.TransactionType == TransactionType.NFT_TX ||
                            x.TransactionType == TransactionType.NFT_BURN)).ToList();

                            if (mempoolList?.Count > 0)
                            {
                                var reject = false;

                                foreach (var tx in mempoolList)
                                {
                                    // The pending sibling's own contract (this parsed the transaction under validation, so any
                                    // pending NFT transaction from the sender refused the sale).
                                    string? mTXSCUID = null;
                                    try { mTXSCUID = TransactionUtility.GetSCTXFunctionAndUID(tx).Item3; } catch { }
                                    if (mTXSCUID == scUID)
                                    {
                                        reject = true;
                                        break;
                                    }
                                }

                                if (reject)
                                    return (txResult, "There is already a TX for this smart contract here.");
                            }

                            var scStateTreiRec = SmartContractStateTrei.GetSmartContractState(scUID);

                            if(scStateTreiRec == null)
                                return (txResult, "SC does not exist.");

                            if (txRequest.FromAddress != scStateTreiRec.OwnerAddress)
                                return (txResult, "You are attempting to transfer a Smart contract you don't own.");

                            if (!scStateTreiRec.IsLocked)
                                return (txResult, "You are attempting to Cancel a Smart contract sale that is not locked.");

                            if (scStateTreiRec.NextOwner == null)
                                return (txResult, "You are attempting to Cancel a Smart contract sale that has no next owner assigned to it.");
                            if (scStateTreiRec.IsToken == true)

                                return (txResult, "You are attempting to sell a Token Smart contract, which is not allowed.");

                            if (scStateTreiRec.PurchaseKeys != null)
                            {
                                if (scStateTreiRec.PurchaseKeys.Contains(keySign))
                                    return (txResult, "This purchase key has already been used for a previous purchase and may not be used again.");
                            }
                        }

                        if (function == "Sale_Start()" || function == "M_Sale_Start()")
                        {
                            var scUID = jobj["ContractUID"]?.ToObject<string?>();
                            var toAddress = jobj["NextOwner"]?.ToObject<string?>();
                            var keySign = jobj["KeySign"]?.ToObject<string?>();
                            var amountSoldFor = jobj["SoldFor"]?.ToObject<decimal?>();
                            var bidSignature = jobj["BidSignature"]?.ToObject<string?>();

                            if (keySign == null)
                                return (txResult, "Keysign cannot be null.");

                            if (scUID == null)
                                return (txResult, "SCUID cannot be null.");

                            if (toAddress == null)
                                return (txResult, "To Address cannot be null.");

                            if (amountSoldFor == null)
                                return (txResult, "Amount Sold For cannot be null.");

                            // NEW-17: a negative price let the completion's payment be negative (VFX minted).
                            var salePriceError = LedgerIntegrityRules.SaleAmounts(txRequest, blockHeight);
                            if (salePriceError != null)
                                return (txResult, salePriceError);

                            // NEW-08 (follow-up): MEMPOOL ADMISSION ONLY - at block verification this node's own mempool decided
                            // whether a block was accepted (possible split).
                            var mempoolList = (blockVerify || blockDownloads) ? new List<Transaction>() : mempool.Query().Where(x => 
                            x.FromAddress == txRequest.FromAddress && 
                            x.Hash != txRequest.Hash && 
                            (x.TransactionType == TransactionType.NFT_SALE || 
                            x.TransactionType == TransactionType.NFT_TX || 
                            x.TransactionType == TransactionType.NFT_BURN)).ToList();

                            if (mempoolList?.Count > 0)
                            {
                                var reject = false;

                                foreach (var tx in mempoolList)
                                {
                                    // The pending sibling's own contract (this parsed the transaction under validation, so any
                                    // pending NFT transaction from the sender refused the sale).
                                    string? mTXSCUID = null;
                                    try { mTXSCUID = TransactionUtility.GetSCTXFunctionAndUID(tx).Item3; } catch { }
                                    if(mTXSCUID == scUID)
                                    {
                                        reject = true;
                                        break;
                                    }
                                }

                                if (reject)
                                    return (txResult, "There is already a TX for this smart contract here.");
                            }

                            if (function == "M_Sale_Start()")
                                bidSignature = "manual";

                            if (scUID != null && toAddress != null && keySign != null && amountSoldFor != null && bidSignature != null)
                            {
                                var scStateTreiRec = SmartContractStateTrei.GetSmartContractState(scUID);
                                if (scStateTreiRec != null)
                                {
                                    if (txRequest.FromAddress != scStateTreiRec.OwnerAddress)
                                        return (txResult, "You are attempting to transfer a Smart contract you don't own.");

                                    if (scStateTreiRec.IsLocked)
                                        return (txResult, "You are attempting to transfer a Smart contract that is locked.");

                                    if (scStateTreiRec.NextOwner != null)
                                        return (txResult, "You are attempting to transfer a Smart contract that has a new owner assigned to it.");

                                    if (scStateTreiRec.IsToken == true)
                                        return (txResult, "You are attempting to sell a Token Smart contract, which is not allowed.");

                                    if (scStateTreiRec.PurchaseKeys != null)
                                    {
                                        if(scStateTreiRec.PurchaseKeys.Contains(keySign))
                                            return (txResult, "This purchase key has already been used for a previous purchase and may not be used again.");
                                    }

                                    // A sale with no recorded key that was cancelled is not listed to its buyer again.
                                    if ((blockHeight ?? ((Globals.LastBlock?.Height ?? 0) + 1)) >= Globals.SaleListingKeyHeight
                                        && scStateTreiRec.CancelledSaleBuyers != null && scStateTreiRec.CancelledSaleBuyers.Contains(toAddress))
                                        return (txResult, "An earlier sale of this contract to this buyer was cancelled; it cannot be listed for sale to the same buyer again.");
                                    
                                    var signatureVerify = Bid.VerifyBidSignature(keySign, amountSoldFor.Value, toAddress, bidSignature);

                                    // Fund-loss audit item 5: "manual" is set above for M_Sale_Start() only, but the string was
                                    // tested, so a plain Sale_Start() carrying it skipped the bid signature. From the height the
                                    // bypass is honoured only for M_Sale_Start().
                                    var saleStartRulesActive = (blockHeight ?? ((Globals.LastBlock?.Height ?? 0) + 1)) >= Globals.SaleStartBidRulesHeight;
                                    if (bidSignature == "manual" && (function == "M_Sale_Start()" || !saleStartRulesActive))
                                        signatureVerify = true;

                                    if(!signatureVerify)
                                        SCLogUtility.Log($"Sig Bad. Key: {keySign} | Amount Sold For: {amountSoldFor.Value} | ToAddress {toAddress} | Sig Script: {bidSignature}", "TransactionValidatorService.VerifyTX");

                                    if (!signatureVerify)
                                        return (txResult, "Bid signature did not verify.");
                                }
                                else
                                {
                                    return (txResult, "SC does not exist.");
                                }
                            }
                            else
                            {
                                return (txResult, "TX Data has a null value in ContractUID, NextOwner, Bid Signature, and/or KeySign");
                            }
                        }

                        if (function == "Sale_Complete()" || function == "M_Sale_Complete()")
                        {
                            //Complete sale logic.
                            var scUID = jobj["ContractUID"]?.ToObject<string?>();
                            var royalty = jobj["Royalty"]?.ToObject<bool?>();
                            var royaltyAmount = jobj["RoyaltyAmount"]?.ToObject<decimal?>();
                            var royaltyPayTo = jobj["RoyaltyPayTo"]?.ToObject<string?>();
                            var transactions = jobj["Transactions"]?.ToObject<List<Transaction>?>();
                            var keySign = jobj["KeySign"]?.ToObject<string?>();

                            // NEW-08 (follow-up): MEMPOOL ADMISSION ONLY - at block verification this node's own mempool decided
                            // whether a block was accepted (possible split).
                            var mempoolList = (blockVerify || blockDownloads) ? new List<Transaction>() : mempool.Query().Where(x =>
                            x.FromAddress == txRequest.FromAddress &&
                            x.Hash != txRequest.Hash &&
                            (x.TransactionType == TransactionType.NFT_SALE ||
                            x.TransactionType == TransactionType.NFT_TX ||
                            x.TransactionType == TransactionType.NFT_BURN)).ToList();
                            // The completion of an earlier sale of it, which no block takes any more, is no reason against this one.
                            mempoolList.RemoveAll(x => WaitingInVain.Is(x, self => self));

                            if (mempoolList?.Count > 0)
                            {
                                var reject = false;

                                foreach (var tx in mempoolList)
                                {
                                    // The pending sibling's own contract (this parsed the transaction under validation, so any
                                    // pending NFT transaction from the sender refused the sale).
                                    string? mTXSCUID = null;
                                    try { mTXSCUID = TransactionUtility.GetSCTXFunctionAndUID(tx).Item3; } catch { }
                                    if (mTXSCUID == scUID)
                                    {
                                        reject = true;
                                        break;
                                    }
                                }

                                if (reject)
                                    return (txResult, "There is already a TX for this smart contract here.");
                            }

                            if (scUID != null && transactions != null && keySign != null)
                            {
                                // Fund-loss audit item 2: the payments' positivity rule (NEW-17) ran only inside the
                                // "record exists" branch below, and that branch had no else - a completion naming a
                                // contract never minted skipped every check while its apply still moved the inner
                                // payments. Both are judged first, at the block's height (admission: tip + 1).
                                var saleRulesHeight = blockHeight ?? ((Globals.LastBlock?.Height ?? 0) + 1);
                                if (saleRulesHeight >= Globals.SaleCompleteContractRulesHeight)
                                {
                                    var saleAmountError = LedgerIntegrityRules.SaleAmounts(txRequest, blockHeight);
                                    if (saleAmountError != null)
                                        return (txResult, saleAmountError);
                                }
                                // The balance check below sums every entry; none may be negative.
                                var saleEntriesError = LedgerIntegrityRules.SaleEntriesNonNegative(txRequest, blockHeight);
                                if (saleEntriesError != null)
                                    return (txResult, saleEntriesError);
                                var salePaymentsOnlyError = LedgerIntegrityRules.SaleEntriesArePayments(transactions, saleRulesHeight);
                                if (salePaymentsOnlyError != null)
                                    return (txResult, salePaymentsOnlyError);
                                var scStateTreiRec = SmartContractStateTrei.GetSmartContractState(scUID);
                                if (scStateTreiRec == null && saleRulesHeight >= Globals.SaleCompleteContractRulesHeight)
                                    return (txResult, "SC does not exist.");
                                if (scStateTreiRec != null)
                                {
                                    if(!scStateTreiRec.IsLocked)
                                        return (txResult, "This NFT has not been locked for purchase.");

                                    if (scStateTreiRec.NextOwner == null)
                                        return (txResult, "There is no next owner specified for this NFT.");

                                    if (scStateTreiRec.IsToken == true)
                                        return (txResult, "You are attempting to sell/buy a Token Smart contract, which is not allowed.");

                                    if (scStateTreiRec.PurchaseKeys != null)
                                    {
                                        if (scStateTreiRec.PurchaseKeys.Contains(keySign))
                                            return (txResult, "This purchase key has already been used for a previous purchase and may not be used again.");
                                    }

                                    if (txRequest.FromAddress != scStateTreiRec.NextOwner)
                                        return (txResult, "You are attempting to purchase a smart contract that does is not locked for you.");

                                    // A completion settles the listing it was written for: it carries the purchase
                                    // key that listing recorded (a sale started below the height recorded none).
                                    if (saleRulesHeight >= Globals.SaleListingKeyHeight && scStateTreiRec.SaleKey != null
                                        && !string.Equals(keySign, scStateTreiRec.SaleKey, StringComparison.Ordinal))
                                        return (txResult, "This completion's purchase key is not the key of the sale in progress.");

                                    if ((txRequest.Amount + txRequest.Fee + transactions.Select(x => x.Amount + x.Fee).Sum()) > from.Balance)  // not sure about this... double check.
                                        return (txResult, "Amount exceeds balance.");

                                    // The stored body is read once the sale is shown to be this sender's to complete: read first, any
                                    // funded account naming any contract ran its read before being refused, at no cost to it.
                                    var scMain = LedgerIntegrityRules.ReadSoldContract(scStateTreiRec.ContractData);
                                    if (scMain == null)
                                        return (txResult, "Failed to decompile smart contract.");

                                    // NEW-17: every payment the apply makes is bound here, on every branch (the royalty-less
                                    // featured branch had no checks; the others were one-sided bounds).
                                    var salePaymentError = SalePaymentError(txRequest, royalty, scStateTreiRec, scMain, blockHeight ?? ((Globals.LastBlock?.Height ?? 0) + 1));
                                    if (salePaymentError != null)
                                        return (txResult, salePaymentError);

                                    if(scMain.Features != null)
                                    {
                                        var isRoyalty = scMain.Features.Exists(x => x.FeatureName == FeatureName.Royalty);
                                        if (isRoyalty)
                                        {
                                            if (royalty == null)
                                                return (txResult, $"Royalty Data was missing! Royalty");

                                            if (royaltyAmount == null)
                                                return (txResult, $"Royalty Data was missing! Royalty Amount");

                                            if (royaltyPayTo == null)
                                                return (txResult, $"Royalty Data was missing! Royalty Pay To");

                                            var royaltyFeat = scMain.Features?.Where(x => x.FeatureName == FeatureName.Royalty).FirstOrDefault();
                                            if (royaltyFeat != null)
                                            {
                                                var royaltyDetails = (RoyaltyFeature)royaltyFeat.FeatureFeatures;

                                                var stRoyaltyAmount = royaltyDetails.RoyaltyAmount;
                                                var stRoyaltyPayTo = royaltyDetails.RoyaltyPayToAddress;
                                                if (royaltyAmount != stRoyaltyAmount)
                                                    return (txResult, "Royalty Amounts do not match up.");

                                                if (royaltyAmount >= 1.0M)
                                                    return (txResult, "Royalty Amount may not exceed 99.99%");

                                                if (stRoyaltyPayTo != royaltyPayTo)
                                                    return (txResult, "Royalty Pay to does not match up.");

                                                var amountPaid = transactions.Sum(x => x.Amount);
                                                var payChecked = scStateTreiRec.PurchaseAmount - amountPaid > 1.0M ? false : true;
                                                if (!payChecked)
                                                    return (txResult, "Purchase amount does not match up with TX amounts.");

                                                if (transactions.Any(x => x.Data == null))
                                                    return (txResult, "Data cannot be missing for any TX.");

                                                var txToSeller = transactions.Where(x => x.Data.Contains("1/2")).FirstOrDefault();

                                                if (txToSeller == null)
                                                    return (txResult, "Could not find TX to seller.");

                                                var txToRoyaltyPayee = transactions.Where(x => x.Data.Contains("2/2")).FirstOrDefault();

                                                if (txToRoyaltyPayee == null)
                                                    return (txResult, "Could not find TX to royalty owner.");

                                                var txToSellerAmountCheck = txToSeller.Amount - (amountPaid * (1.0M - stRoyaltyAmount)) > 1 ? false : true;
                                                var txToRoyaltyAmountCheck = txToRoyaltyPayee.Amount - (amountPaid * stRoyaltyAmount) > 1 ? false : true;

                                                if (!txToSellerAmountCheck)
                                                    return (txResult, "Amount to seller does not match.");

                                                if (!txToRoyaltyAmountCheck)
                                                    return (txResult, "Amount to royalty owner does not match.");

                                                if (txToSeller.FromAddress != scStateTreiRec.NextOwner)
                                                    return (txResult, "You are attempting to purchase a smart contract that does is not locked for you.");
                                                if (txToRoyaltyPayee.FromAddress != scStateTreiRec.NextOwner)
                                                    return (txResult, "You are attempting to purchase a smart contract that does is not locked for you.");

                                                if (txToSeller.ToAddress != scStateTreiRec.OwnerAddress)
                                                    return (txResult, $"Funds are being sent to the wrong owner. You are sending here: {txToSeller.ToAddress}, but should be sending here {scStateTreiRec.OwnerAddress}");
                                                if (txToRoyaltyPayee.ToAddress != stRoyaltyPayTo)
                                                    return (txResult, $"Funds are being sent to the wrong Royalty Address. You are sending here: {txToRoyaltyPayee.ToAddress}, but should be sending here {stRoyaltyPayTo}");

                                                if (!string.IsNullOrEmpty(txToSeller.Signature))
                                                {
                                                    var isTxValid = SignatureService.VerifySignature(txToSeller.FromAddress, txToSeller.Hash, txToSeller.Signature);
                                                    if (!isTxValid)
                                                        return (txResult, "Signature Failed to verify for tx to seller.");
                                                }
                                                else
                                                {
                                                    return (txResult, "Signature to from seller tx cannot be null.");
                                                }

                                                if (!string.IsNullOrEmpty(txToRoyaltyPayee.Signature))
                                                {
                                                    var isTxValid = SignatureService.VerifySignature(txToRoyaltyPayee.FromAddress, txToRoyaltyPayee.Hash, txToRoyaltyPayee.Signature);
                                                    if (!isTxValid)
                                                        return (txResult, "Signature Failed to verify for tx to royalty payee.");
                                                }
                                                else
                                                {
                                                    return (txResult, "Signature cannot be null for royalty tx.");
                                                }
                                            }
                                        }
                                    }
                                    else
                                    {
                                        var sellerTx = transactions.FirstOrDefault();
                                        if(sellerTx == null) 
                                            return (txResult, "Seller TX cannot be missing.");

                                        var sellerPayAmountCheck = scStateTreiRec.PurchaseAmount - sellerTx.Amount > 1.0M ? false : true;

                                        if(!sellerPayAmountCheck)
                                            return (txResult, "Amount in transaction does not match the state amount.");

                                        if (sellerTx.FromAddress != scStateTreiRec.NextOwner)
                                            return (txResult, "You are attempting to purchase a smart contract that does is not locked for you.");

                                        if (sellerTx.ToAddress != scStateTreiRec.OwnerAddress)
                                            return (txResult, $"Funds are being sent to the wrong owner. You are sending here: {sellerTx.ToAddress}, but should be sending here {scStateTreiRec.OwnerAddress}");

                                        if (!string.IsNullOrEmpty(sellerTx.Signature))
                                        {
                                            var isTxValid = SignatureService.VerifySignature(sellerTx.FromAddress, sellerTx.Hash, sellerTx.Signature);
                                            if (!isTxValid)
                                                return (txResult, "Signature Failed to verify for tx to seller.");
                                        }
                                        else
                                        {
                                            return (txResult, "Signature to from seller tx cannot be null.");
                                        }
                                    }

                                }
                            }
                            else
                            {
                                return (txResult, "Missing the proper purchase data.");
                            }
                        }

                    }
                    catch(Exception ex)
                    {
                        return (txResult, $"Unknown TX Error: {ApiErrorText.For(ex)}");
                    }
                    
                }

                if (txRequest.TransactionType == TransactionType.ADNR)
                {
                    var txData = txRequest.Data;
                    var badAdnrTx = Globals.BadADNRTxList.Exists(x => x == txRequest.Hash);
                    if (txData != null && !badAdnrTx)
                    {
                        try
                        {
                            var jobj = ConsensusData.ParseObjectNoDates(txData, dataReaderHeight);
                            var function = (string)jobj["Function"];

                            if (function == "AdnrCreate()")
                            {
                                if (txRequest.FromAddress.StartsWith("xRBX"))
                                    return (txResult, "A reserve account may not create an ADNR.");

                                var name = (string)jobj["Name"];
                                if (LedgerIntegrityRules.AdnrNameError(name, blockHeight ?? (Globals.LastBlock?.Height ?? 0) + 1) is { } nameGrammar)
                                    return (txResult, nameGrammar);

                                var adnrList = Adnr.GetAdnr();
                                if (adnrList != null)
                                {
                                    if(!string.IsNullOrEmpty(name))
                                    {
                                        var nameRBX = name.ToLower() + ".vfx";
                                        var nameCheck = adnrList.FindOne(x => x.Name == name || x.Name == nameRBX);
                                        if (nameCheck != null)
                                        {
                                            return (txResult, "Name has already been taken.");
                                        }
                                        // A name registered before V4Height is stored "label.rbx", and "label.vfx" was free to
                                        // take: one label then had two owners. From the height the legacy spelling holds the label.
                                        var legacyName = name.ToLower() + ".rbx";
                                        if ((blockHeight ?? (Globals.LastBlock?.Height ?? 0) + 1) >= Globals.LegacyNameReservedHeight
                                            && adnrList.FindOne(x => x.Name == legacyName) != null)
                                        {
                                            return (txResult, "Name has already been taken.");
                                        }
                                    }
                                    
                                    var addressCheck = adnrList.FindOne(x => x.Address == txRequest.FromAddress);
                                    if (addressCheck != null)
                                    {
                                        return (txResult, NameAddressTaken);
                                    }

                                    if (txRequest.ToAddress != "Adnr_Base")
                                    {
                                        return (txResult, "To Address was not the Adnr_Base.");
                                    }
                                }
                            }

                            if (function == "AdnrDelete()")
                            {
                                if (txRequest.FromAddress.StartsWith("xRBX"))
                                    return (txResult, "A reserve account may not delete an ADNR.");

                                var adnrList = Adnr.GetAdnr();
                                if (adnrList != null)
                                {
                                    var addressCheck = adnrList.FindOne(x => x.Address == txRequest.FromAddress);
                                    if (addressCheck == null)
                                    {
                                        return (txResult, "Address is not associated with a DNR.");
                                    }

                                    if (txRequest.ToAddress != "Adnr_Base")
                                    {
                                        return (txResult, "To Address was not the Adnr_Base.");
                                    }
                                }
                            }

                            if (function == "AdnrTransfer()")
                            {
                                if (txRequest.FromAddress.StartsWith("xRBX"))
                                    return (txResult, "A reserve account may not transfer an ADNR.");

                                var adnrList = Adnr.GetAdnr();
                                if (adnrList != null)
                                {
                                    var addressCheck = adnrList.FindOne(x => x.Address == txRequest.FromAddress);
                                    if (addressCheck == null)
                                    {
                                        return (txResult, "Address is not associated with a DNR.");
                                    }

                                    var toAddressCheck = adnrList.FindOne(x => x.Address == txRequest.ToAddress);
                                    if (toAddressCheck != null)
                                    {
                                        return (txResult, NameRecipientTaken);
                                    }
                                }
                            }

                            if (function == "BTCAdnrCreate()")
                            {
                                if (txRequest.FromAddress.StartsWith("xRBX"))
                                    return (txResult, "A reserve account may not create an ADNR.");

                                var name = (string?)jobj["Name"];
                                var btcAddress = (string?)jobj["BTCAddress"];
                                var message = (string?)jobj["Message"];
                                var signature = (string?)jobj["Signature"];

                                if (name == null || btcAddress == null || message == null || signature == null)
                                    return (txResult, "TX data not properly formatted. Something was null.");

                                var adnrList = BitcoinAdnr.GetBitcoinAdnr();

                                if (adnrList != null)
                                {
                                    if (!string.IsNullOrEmpty(name))
                                    {
                                        var nameRBX = name.ToLower() + ".btc";
                                        var nameCheck = adnrList.FindOne(x => x.Name == name || x.Name == nameRBX);
                                        if (nameCheck != null)
                                        {
                                            return (txResult, "Name has already been taken.");
                                        }
                                    }
                                    else
                                    {
                                        return (txResult, "Name may not be blank or empty.");
                                    }

                                    var addressCheck = adnrList.FindOne(x => x.BTCAddress == btcAddress);
                                    if (addressCheck != null)
                                    {
                                        return (txResult, NameAddressTaken);
                                    }

                                    if (txRequest.ToAddress != "Adnr_Base")
                                    {
                                        return (txResult, "To Address was not the Adnr_Base.");
                                    }

                                    //This part is very important
                                    //Ensure that someone else is not attempting to assign an ADNR to another BTC address they don't own
                                    //Rules:
                                    //1. Must be a valid signature from the BTC address
                                    //2. Message must be a timestamp no older than 30 minutes. 
                                    //From BtcNameSignerOwnsAddressHeight the signer is BTCAddress's own key and the message names this sender and name.
                                    long messageTimestamp;
                                    if ((blockHeight ?? (Globals.LastBlock?.Height ?? 0) + 1) >= Globals.BtcNameSignerOwnsAddressHeight)
                                    {
                                        //The apply stores Name + ".btc", so a Name carrying the suffix would store a name the signer never signed.
                                        if (name.Contains(".btc", StringComparison.OrdinalIgnoreCase))
                                            return (txResult, "Name may not contain network suffix '.btc'!");
                                        var boundError = Bitcoin.Services.BtcNameSignatures.Check(message, signature, btcAddress, txRequest.FromAddress, name + ".btc", Globals.BTCNetwork, out messageTimestamp);
                                        if (boundError != null)
                                            return (txResult, boundError);
                                    }
                                    else
                                    {
                                        var signatureValid = Bitcoin.Services.SignatureService.VerifySignature(message, signature);
                                        if (!signatureValid)
                                            return (txResult, "Invalid BTC Signature");
                                        var messageParse = long.TryParse(message, out messageTimestamp);

                                        if (!messageParse)
                                            return (txResult, "Improper Message Format. Message must be a timestamp.");
                                    }

                                    if (ClockRules.BtcMessageTooOld(messageTimestamp, blockTime, blockDownloads))
                                        return (txResult, "Signature message is too old. Please resubmit a new tx.");
                                }
                            }

                            if(function == "BTCAdnrTransfer()")
                            {
                                if (txRequest.FromAddress.StartsWith("xRBX"))
                                    return (txResult, "A reserve account may not transfer an ADNR.");

                                var BTCToAddress = (string?)jobj["BTCToAddress"];
                                var BTCFromAddress = (string?)jobj["BTCFromAddress"];

                                if (BTCToAddress == null || BTCFromAddress == null)
                                    return (txResult, "TX data not properly formatted. Something was null.");

                                var adnrList = BitcoinAdnr.GetBitcoinAdnr();

                                if (adnrList != null)
                                {
                                    var addressCheck = adnrList.FindOne(x => x.BTCAddress == BTCFromAddress && x.RBXAddress == txRequest.FromAddress);
                                    if (addressCheck == null)
                                    {
                                        return (txResult, "Address is not associated with an active DNR");
                                    }

                                    var toAddressCheck = adnrList.FindOne(x => x.BTCAddress == BTCToAddress);
                                    if (toAddressCheck != null)
                                    {
                                        return (txResult, NameAddressTaken);
                                    }

                                    //From BtcNameSignerOwnsAddressHeight the receiving Bitcoin key accepts the name for the new owner.
                                    if ((blockHeight ?? (Globals.LastBlock?.Height ?? 0) + 1) >= Globals.BtcNameSignerOwnsAddressHeight)
                                    {
                                        var acceptMessage = (string?)jobj["BTCToMessage"];
                                        var acceptSignature = (string?)jobj["BTCToSignature"];
                                        if (acceptMessage == null || acceptSignature == null)
                                            return (txResult, "The receiving BTC address must sign the transfer.");

                                        //The name moved is the one the receiver signed, among the sender's records at the address (the apply picks it the same way).
                                        var signedRecord = StateData.SignedBtcNameRecord(adnrList, BTCFromAddress, txRequest.FromAddress, acceptMessage);
                                        if (signedRecord == null)
                                            return (txResult, "The receiving BTC address's signature names a name the sender does not hold at that address.");

                                        var acceptError = Bitcoin.Services.BtcNameSignatures.Check(acceptMessage, acceptSignature, BTCToAddress, txRequest.ToAddress, signedRecord.Name, Globals.BTCNetwork, out var acceptTimestamp);
                                        if (acceptError != null)
                                            return (txResult, acceptError);

                                        if (ClockRules.BtcAcceptanceTooOld(acceptTimestamp, blockTime, blockDownloads))
                                            return (txResult, "The receiving BTC address's signature is too old. Please sign again.");
                                    }
                                }

                            }
                            if (function == "BTCAdnrDelete()")
                            {
                                if (txRequest.FromAddress.StartsWith("xRBX"))
                                    return (txResult, "A reserve account may not delete an ADNR.");

                                var BTCFromAddress = (string?)jobj["BTCFromAddress"];

                                if (BTCFromAddress == null)
                                    return (txResult, "TX data not properly formatted. Something was null.");

                                var adnrList = BitcoinAdnr.GetBitcoinAdnr();

                                if (adnrList != null)
                                {
                                    var addressCheck = adnrList.FindOne(x => x.BTCAddress == BTCFromAddress && x.RBXAddress == txRequest.FromAddress);
                                    if (addressCheck == null)
                                    {
                                        return (txResult, "Address is not associated with an active DNR");
                                    }
                                }
                            }

                            if (Globals.LastBlock.Height >= Globals.V1ValHeight)
                            {
                                if (txRequest.Amount < Globals.ADNRRequiredRBX)
                                    return (txResult, $"There must be at least {Globals.ADNRRequiredRBX} VFX to perform an ADNR Function.");
                            }
                            else
                            {
                                if (txRequest.Amount < 1.0M)
                                    return (txResult, $"There must be at least 1 VFX to perform an ADNR Function.");
                            }
                            

                        }
                        catch (Exception ex)
                        {                            
                            ErrorLogUtility.LogError("Failed to deserialized TX Data for ADNR", "TransactionValidatorService.VerifyTx()");
                            return (txResult, "Failed to deserialized TX Data for ADNR");
                        }
                    }
                }

                if(txRequest.TransactionType == TransactionType.VOTE_TOPIC)
                {
                    var txData = txRequest.Data;
                    if(txData != null)
                    {
                        try
                        {
                            if (txRequest.FromAddress.StartsWith("xRBX"))
                                return (txResult, "A reserve account may not performing voting actions.");

                            var jobj = ConsensusData.ParseObjectNoDates(txData, dataReaderHeight);
                            if(jobj != null)
                            {
                                var function = (string)jobj["Function"];
                                TopicTrei topic = jobj["Topic"].ToObject<TopicTrei>();//review this to ensure deserialization works.
                                // From the height a topic's end of voting names its instant: a date with no offset is read in
                                // each node's own time zone when it is stored, so nodes would hold different instants. Checked
                                // for every function, since the apply stores the topic whatever the function. Refused at admission at every height.
                                if (topic != null && topic.VotingEndDate.Kind == DateTimeKind.Unspecified
                                    && (blockHeight == null || blockHeight.Value >= Globals.PathAuditRulesHeight))
                                    return (txResult, VotingEndDateNeedsOffsetReason);
                                // The apply stores the topic whatever the function, and every rule below is a TopicAdd()'s: one
                                // carrying another function mined a topic with any owner, counts and end date. From the height,
                                // and at admission at every height.
                                if (function != "TopicAdd()" && (blockHeight == null || blockHeight.Value >= Globals.VoteTopicRulesHeight))
                                    return (txResult, VoteTopicIsTopicAddReason);
                                if (function == "TopicAdd()")
                                {
                                    if (topic == null)
                                        return (txResult, "Topic trei record cannot be null.");

                                    if(txRequest.ToAddress != "Topic_Base")
                                        return (txResult, "To Address must be Topic_Base.");

                                    if (txRequest.Amount < Globals.TopicRequiredRBX)
                                        return (txResult, $"There must be at least {Globals.TopicRequiredRBX} VFX to create a Topic.");

                                    var topicSig = topic.TopicOwnerSignature;
                                    if(!string.IsNullOrEmpty(topicSig))
                                    {
                                        var isTopicSigValid = SignatureService.VerifySignature(txRequest.FromAddress, topic.TopicUID, topicSig);
                                        if(isTopicSigValid)
                                        {
                                            if ((blockHeight ?? ((Globals.LastBlock?.Height ?? 0) + 1)) >= Globals.TopicAddDeterministicHeight)
                                            {
                                                var topicRefusal = TopicAddRefusal(txRequest, topic, blockTime, admission: blockHeight == null);
                                                if (topicRefusal != null)
                                                    return (txResult, topicRefusal);
                                            }
                                            else if(!blockDownloads)
                                            {
                                                //checks if topic height is within realm of mem blocks
                                                if (!Globals.MemBlocks.Values.Where(x => x == topic.BlockHeight).Any())
                                                {
                                                    return (txResult, "Your topic was not created within the realm of memblocks.");
                                                }

                                                //checks if validator has solved block in past 30 days
                                                
                                                var validatorList = Globals.ActiveValidatorDict;
                                                var valExist = validatorList.ContainsKey(txRequest.FromAddress);
                                                if (!valExist)
                                                    return (txResult, "Validator has not crafted a block. Please wait til you craft a block to create a topic.");

                                                if (topic.VoterType == TopicVoterType.Validator)
                                                {
                                                    var stAcct = StateData.GetSpecificAccountStateTrei(txRequest.FromAddress);
                                                    if (stAcct != null)
                                                    {
                                                        var balance = (stAcct.Balance - (txRequest.Amount + txRequest.Fee));
                                                        if (balance < ValidatorService.ValidatorRequiredAmount())
                                                        {
                                                            return (txResult, $"Balance is under {ValidatorService.ValidatorRequiredAmount()}. Topic will not be allowed.");
                                                        }
                                                    }
                                                    else
                                                    {
                                                        return (txResult, "Could not locate account in state trei.");
                                                    }
                                                }
                                                if (topic.VoterType == TopicVoterType.Adjudicator)
                                                {
                                                    var adjs = Globals.AdjNodes.Values.ToList();
                                                    var isAdj = adjs.Exists(x => x.Address == txRequest.FromAddress);
                                                    if (!isAdj)
                                                    {
                                                        return (txResult, $"The from addesss ({txRequest.FromAddress}) is not in the adjudicator pool.");
                                                    }
                                                }

                                                var activeTopics = TopicTrei.GetSpecificTopicByAddress(txRequest.FromAddress, true);
                                                if (activeTopics != null)
                                                    return (txResult, "Only one active topic per address is allowed.");

                                                
                                                if(topic.VoteTopicCategory == VoteTopicCategories.AdjVoteIn)
                                                {
                                                    try
                                                    {
                                                        var adjVoteReq = JsonConvert.DeserializeObject<AdjVoteInReqs>(topic.TopicDescription);
                                                        if (adjVoteReq != null)
                                                        {
                                                            var adjVoteReqResult = VoteValidatorService.ValidateAdjVoteIn(adjVoteReq);
                                                            if(!adjVoteReqResult)
                                                            {
                                                                return (txResult, "You did not meet the required specs or information was not completed. This topic has been cancelled.");
                                                            }
                                                        }
                                                        else
                                                        {
                                                            return (txResult, "Topic description was missing the Adj Vote in Requirements.");
                                                        }

                                                        var topicSize = topic.TopicDescription.Length + topic.TopicName.Length;
                                                        if(topicSize > 2800)
                                                        {
                                                            return (txResult, "Topic is larger than the 2800 limit.");
                                                        }
                                                    }
                                                    catch (Exception ex) { VerifiedXCore.Data.StateData.IsOutOfMemory(ex); }
                                                }
                                            }
                                        }
                                        else
                                        {
                                            return (txResult, "Topic Signature was not valid.");
                                        }
                                    }
                                    else
                                    {
                                        return (txResult, "Topic missing signature. A signature is required to send a voting topic.");
                                    }
                                }
                            }
                        }
                        catch(Exception ex)
                        {                            
                            ErrorLogUtility.LogError("Failed to deserialized TX Data for Topic", "TransactionValidatorService.VerifyTx()");
                            return (txResult, "Failed to deserialized TX Data for Topic");
                        }
                    }
                    else
                    {
                        return (txResult, "TX Data cannot be null on a vote Topic.");
                    }
                    
                }

                if (txRequest.TransactionType == TransactionType.VOTE)
                {
                    var txData = txRequest.Data;
                    if (txData != null)
                    {
                        try
                        {
                            if (txRequest.FromAddress.StartsWith("xRBX"))
                                return (txResult, "A reserve account may not performing voting actions.");

                            var jobj = ConsensusData.ParseObjectNoDates(txData, dataReaderHeight);
                            if (jobj != null)
                            {
                                var function = (string)jobj["Function"];
                                Vote vote = ClockRules.TopicVoteOf(jobj);
                                // A mempool and a proposal ask for a TopicVote() at every height.
                                if (!Vote.Counts(function, blockHeight ?? long.MaxValue))
                                    return (txResult, VoteIsTopicVoteReason);
                                if (function == "TopicVote()")
                                {
                                    if (vote == null)
                                        return (txResult, "Vote record cannot be null.");

                                    if (txRequest.ToAddress != "Vote_Base")
                                        return (txResult, "To Address must be Vote_Base.");

                                    var topic = TopicTrei.GetSpecificTopic(vote.TopicUID);
                                    if(topic == null)
                                        return (txResult, "Topic does not exist.");

                                    // A topic made before the height with an end date written without an offset is stored at a
                                    // different instant on each node, so a vote on it is refused from the height. Judged from the
                                    // topic's own transaction in its block, which every node holds alike.
                                    if ((blockHeight == null || blockHeight.Value >= Globals.PathAuditRulesHeight)
                                        && topic.BlockHeight < Globals.PathAuditRulesHeight && TopicEndDateWrittenWithoutOffset(topic))
                                        return (txResult, TopicEndDateWithoutOffsetReason);

                                    // From the height the end of voting is read as the moment it is (a stored date comes
                                    // back in the node's local time; compared as it stood, the answer followed the
                                    // node's time zone), against the block's timestamp in a block.
                                    var votingEnded = ClockRules.TopicVotingEnded(topic.VotingEndDate, (blockHeight ?? ((Globals.LastBlock?.Height ?? 0) + 1)) >= Globals.PathAuditRulesHeight, blockTime);
                                    if (votingEnded)
                                        return (txResult, "Voting for this topic has ended.");

                                    //from address must equal vote address
                                    //validator address must equal vote address
                                    if (txRequest.FromAddress != vote.Address)
                                        return (txResult, "Vote address must match the transactions From Address.");

                                    var voteExist = Vote.CheckSpecificAddressVoteOnTopic(vote.Address, vote.TopicUID, blockHeight ?? ((Globals.LastBlock?.Height ?? 0) + 1));

                                    if(voteExist)
                                        return (txResult, "You have already voted on this topic and may not do so again.");
                                }

                                if (AsksForTheVotersBalance(function, blockHeight ?? ((Globals.LastBlock?.Height ?? 0) + 1)))
                                {
                                    var stAcct = StateData.GetSpecificAccountStateTrei(txRequest.FromAddress);
                                    if (stAcct != null)
                                    {
                                        var balance = (stAcct.Balance - (txRequest.Amount + txRequest.Fee));
                                        if (balance < ValidatorService.ValidatorRequiredAmount())
                                        {
                                            return (txResult, $"Balance is under {ValidatorService.ValidatorRequiredAmount()}. Vote will not be allowed.");
                                        }
                                    }
                                    else
                                    {
                                        return (txResult, "Could not locate account in state trei.");
                                    }
                                }
                            }

                        }
                        catch (Exception ex)
                        {                            
                            ErrorLogUtility.LogError("Failed to deserialized TX Data for Topic", "TransactionValidatorService.VerifyTx()");
                            return (txResult, "Failed to deserialized TX Data for Topic");
                        }
                    }
                    else
                    {
                        return (txResult, "TX Data cannot be null on a vote Topic.");
                    }

                }

                if (txRequest.TransactionType == TransactionType.DSTR)
                {
                    var badDSTTx = Globals.BadDSTList.Exists(x => x == txRequest.Hash);
                    var txData = txRequest.Data;
                    if (txData != null && !badDSTTx)
                    {
                        try
                        {
                            if (txRequest.FromAddress.StartsWith("xRBX"))
                                return (txResult, "A reserve account may not performing DST actions.");

                            if (txRequest.ToAddress != "DecShop_Base")
                                return (txResult, "To Address must be DecShop_Base.");

                            var jobj = ConsensusData.ParseObjectNoDates(txData, dataReaderHeight);
                            if (jobj != null)
                            {
                                var function = (string?)jobj["Function"];
                                if (function == "DecShopDelete()")
                                {
                                    if (Globals.LastBlock.Height < Globals.TXHeightRule3)
                                    {
                                        if (txRequest.Amount < Globals.DecShopRequiredRBX)
                                            return (txResult, $"There must be at least {Globals.DecShopRequiredRBX} VFX to delete a Auction House.");
                                    }
                                    else
                                    {
                                        if (txRequest.Amount < Globals.DecShopDeleteRequiredRBX)
                                            return (txResult, $"There must be at least {Globals.DecShopDeleteRequiredRBX} VFX to delete a Auction House.");
                                    }
                                    
                                    string dsUID = jobj["UniqueId"].ToObject<string?>();
                                    if (!string.IsNullOrEmpty(dsUID))
                                    {
                                        //ensure they own the shop
                                        var treiRec = DecShop.GetDecShopStateTreiLeaf(dsUID);
                                        if (treiRec != null)
                                        {
                                            if (treiRec.OwnerAddress != txRequest.FromAddress)
                                                return (txResult, "You must be the valid owner of this shop.");

                                            //if (txRequest.Amount < Globals.DecShopDeleteRequiredRBX)
                                            //    return (txResult, $"There must be at least {Globals.DecShopDeleteRequiredRBX} RBX to delete a Auction House.");
                                        }
                                        else
                                        {
                                            return (txResult, "No record found to delete.");
                                        }
                                    }
                                }
                                else
                                {
                                    DecShop decshop = jobj["DecShop"].ToObject<DecShop>();

                                    if (decshop == null)
                                        return (txResult, "DecShop record cannot be null.");

                                    var result = DecShop.CheckURL(decshop.DecShopURL);
                                    if (!result)
                                        return (txResult, "URL does not meet requirements.");

                                    var wordCount = decshop.Description.ToWordCountCheck(200);
                                    var descLength = decshop.Description.ToLengthCheck(1200);
                                    var nameLength = decshop.Name.ToLengthCheck(64);

                                    if (!wordCount || !descLength)
                                        return (txResult, $"Failed to insert/update. Description Word Count Allowed: {200}. Description length allowed: {1200}");

                                    if (!nameLength)
                                        return (txResult, $"Failed to insert/update. Name length allowed: {64}");

                                    if (function == "DecShopCreate()")
                                    {
                                        if (DecShopOwnerRefusal(txRequest, decshop, blockHeight ?? ((Globals.LastBlock?.Height ?? 0) + 1)) is { } shopOwner)
                                            return (txResult, shopOwner);
                                        if (txRequest.Amount < Globals.DecShopRequiredRBX)
                                            return (txResult, $"There must be at least {Globals.DecShopRequiredRBX} VFX to create a Auction House.");

                                        var urlValid = DecShop.ValidStateTreiURL(decshop.DecShopURL);
                                        if (!urlValid)
                                            return (txResult, "The URL in this TX has already been used. URLs must be unique.");
                                        var recExist = DecShop.GetDecShopStateTreiLeaf(decshop.UniqueId);
                                        if (recExist != null)
                                            return (txResult, ShopIdTaken);
                                    }
                                    if (function == "DecShopUpdate()")
                                    {
                                        //ensure they own the shop
                                        var treiRec = DecShop.GetDecShopStateTreiLeaf(decshop.UniqueId);
                                        if (treiRec != null)
                                        {
                                            // First: nothing more is read for an update that is not the owner's.
                                            if (treiRec.OwnerAddress != txRequest.FromAddress)
                                                return (txResult, "You must be the valid owner of this shop.");

                                            //86400 seconds in a day
                                            var lastUpdateTime = ClockRules.DecShopUpdateNow() - treiRec.UpdateTimestamp;
                                            // From the height: the last update's time is its block's (the stored one
                                            // is the clock of the node at the moment it applied the update, a different
                                            // number on every node), and in a block "now" is the block's timestamp.
                                            if ((blockHeight ?? ((Globals.LastBlock?.Height ?? 0) + 1)) >= Globals.PathAuditRulesHeight)
                                            {
                                                if (BlockchainData.StoredBlockTimeAt(treiRec.LatestBlockHeight) is { } lastUpdateBlockTime)
                                                    lastUpdateTime = ClockRules.DecShopWaitNow(blockTime) - lastUpdateBlockTime;
                                            }

                                            if (lastUpdateTime < 43200)
                                            {
                                                if (txRequest.Amount < Globals.DecShopUpdateRequiredRBX)
                                                    return (txResult, $"There must be at least {Globals.DecShopUpdateRequiredRBX} VFX to Update an Auction House more than 1 time in 12 hours.");
                                            }
                                            if (decshop.DecShopURL.ToLower() != treiRec.DecShopURL.ToLower())
                                            {
                                                var urlValid = DecShop.ValidStateTreiURL(decshop.DecShopURL);
                                                if (!urlValid)
                                                    return (txResult, "The URL in this TX has already been used. URLs must be unique.");
                                            }
                                        }
                                        else
                                        {
                                            return (txResult, "No record found to update.");
                                        }
                                    }
                                }
                            }
                        }
                        catch { return (txResult, $"TX not formatted properly."); }
                    }
                }
                if(txRequest.TransactionType == TransactionType.RESERVE)
                {
                    var txData = txRequest.Data;
                    // Fund-loss audit item 3: from this height a RESERVE transaction that throws while being read is
                    // refused (the empty catch below let it through), and Recover() must carry its recovery signature.
                    var reserveRulesActive = (blockHeight ?? ((Globals.LastBlock?.Height ?? 0) + 1)) >= Globals.ReserveRecoverRulesHeight;
                    if (txData != null)
                    {
                        try
                        {
                            if (txRequest.ToAddress != "Reserve_Base")
                                return (txResult, "To Address must be Reserve_Base.");

                            if (!txRequest.FromAddress.StartsWith("xRBX"))
                                return (txResult, "Not a valid Reserve Account address. Must start with 'xRBX'");

                            var jobj = ConsensusData.ParseObjectNoDates(txData, dataReaderHeight);
                            if (jobj != null)
                            {
                                var function = (string?)jobj["Function"];
                                if(function != null)
                                {
                                    if (function == "Register()")
                                    {
                                        runReserveCheck = false;

                                        if (txRequest.Amount < Globals.RSRVAccountRegisterRBX)
                                            return (txResult, $"There must be at least {Globals.RSRVAccountRegisterRBX} VFX to register a Reserve Account on network.");

                                        string reserveAddress = txRequest.FromAddress;
                                        string recoveryAddress = jobj["RecoveryAddress"].ToObject<string>();
                                        // Not the reserve itself: Recover() reads the reserve and its recovery account as two
                                        // copies and wrote the reserve's emptied copy last, destroying its balance (fifth
                                        // review, round 30). From the path-audit rules.
                                        if ((blockHeight ?? (Globals.LastBlock?.Height ?? 0) + 1) >= Globals.PathAuditRulesHeight
                                            && string.Equals(recoveryAddress, reserveAddress, StringComparison.OrdinalIgnoreCase))
                                            return (txResult, "A reserve account's recovery address is another address.");
                                        if(!string.IsNullOrEmpty(reserveAddress) && !string.IsNullOrEmpty(recoveryAddress))
                                        {
                                            var stateRec = StateData.GetSpecificAccountStateTrei(reserveAddress);
                                            if(stateRec != null)
                                            {
                                                if (stateRec.RecoveryAccount != null)
                                                    return (txResult, $"Address already has a recovery account: {stateRec.RecoveryAccount}");

                                                if (stateRec.Balance - (txRequest.Amount + txRequest.Fee) < 0.5M)
                                                    return (txResult, "This transaction will make the balance too low. Must maintain a balance above 0.5 VFX with a Reserve Account.");
                                            }
                                            else
                                            {
                                                return (txResult, "Could not find a state trei leaf record.");
                                            }
                                        }
                                        else
                                        {
                                            return (txResult, "Could not find a proper reserve address and recovery address");
                                        }
                                    }

                                    if(function == "CallBack()")
                                    {
                                        runReserveCheck = false;
                                        ReserveTransactions? payment = null;
                                        string hash = jobj["Hash"].ToObject<string>();
                                        if(!string.IsNullOrEmpty(hash))
                                        {
                                            // The hash is a transaction's, in hex. The block path below looked a row up by the
                                            // text, then searched the chain with the spaces taken out and saved a new pending
                                            // row under the text as given: a call-back naming a reserve transaction's hash with
                                            // a space in it refunded it a second time (fifth review, round 27). No transaction
                                            // in mainnet or testnet history has such a call-back.
                                            if (!hash.All(Uri.IsHexDigit))
                                                return (txResult, "A call-back names a transaction hash in hex.");
                                            var callBackNow = ClockRules.CallBackClock(); // read before the lookups, as it always was

                                            var rTx = ReserveTransactions.GetTransactions(hash);
                                            // A row of a RESERVE transaction (Register, CallBack, Recover) is never written by the
                                            // apply; only the block-path search below wrote one, on the nodes that validated some
                                            // block, kept even when that block was refused. From the path-audit rules (no search) a
                                            // call-back found by such a row on some nodes was refused by the others (fifth review,
                                            // round 29): it counts as no row.
                                            if (rTx != null && rTx.TransactionType == TransactionType.RESERVE
                                                && (blockHeight ?? (Globals.LastBlock?.Height ?? 0) + 1) >= Globals.PathAuditRulesHeight)
                                                rTx = null;
                                            if(rTx == null)
                                            {
                                                if(!blockVerify)
                                                    return (txResult, "Could not find a reserve transaction with that hash.");
                                                // From the path-audit rules a block's call-back needs the row as admission does: the
                                                // chain search below read every block of the chain before the signature was checked,
                                                // once per such call-back, on every validating node (fifth review, round 28). Every
                                                // delayed transaction leaves a row when it is applied.
                                                if ((blockHeight ?? (Globals.LastBlock?.Height ?? 0) + 1) >= Globals.PathAuditRulesHeight)
                                                    return (txResult, "Could not find a reserve transaction with that hash.");

                                                var txSearchResult = await TransactionData.GetNetworkTXByHash(hash, 0, false, true);

                                                if (txSearchResult != null && !string.Equals(txSearchResult.Hash, hash, StringComparison.Ordinal))
                                                    txSearchResult = null; // found only under another spelling

                                                if(txSearchResult != null)
                                                {
                                                    if(txSearchResult.UnlockTime == null)
                                                        return (txResult, "This TX has no unlock time.");

                                                    if (txSearchResult.UnlockTime < txRequest.Timestamp)
                                                        return (txResult, "This TX has already passed and can no longer be called back.");

                                                    rTx = new ReserveTransactions { 
                                                        FromAddress = txSearchResult.FromAddress, 
                                                        ConfirmTimestamp = (long)txSearchResult.UnlockTime,
                                                        Hash = hash,
                                                        ToAddress = txSearchResult.ToAddress,
                                                        Amount = txSearchResult.Amount,
                                                        Data = txSearchResult.Data,
                                                        Fee = txSearchResult.Fee,
                                                        Height = txSearchResult.Height,
                                                        Nonce = txSearchResult.Nonce,
                                                        ReserveTransactionStatus = ReserveTransactionStatus.Pending,
                                                        Signature = txSearchResult.Signature,
                                                        Timestamp = txSearchResult.Timestamp,
                                                        TransactionType = txSearchResult.TransactionType,
                                                        UnlockTime = txSearchResult.UnlockTime
                                                    };

                                                    // A RESERVE transaction is not a delayed payment: its row moves nothing, and kept on
                                                    // some nodes only it made call-backs judged differently (round 29). Not saved.
                                                    if (txSearchResult.TransactionType != TransactionType.RESERVE)
                                                        ReserveTransactions.SaveReserveTx(rTx);
                                                }
                                            }

                                            if (rTx == null)
                                                return (txResult, "Could not find a reserve transaction with that hash.");

                                            if(rTx.ReserveTransactionStatus != ReserveTransactionStatus.Pending)
                                                return (txResult, $"This TX already has a status of: {rTx.ReserveTransactionStatus}");

                                            if (rTx.FromAddress != txRequest.FromAddress)
                                                return (txResult, "From address does not match the reserve tx from address. Cannot call back.");

                                            // Use this block's height for both the signed wait and the parent's settlement cutoff.
                                            if (ClockRules.CallBackPassed(rTx, blockTime, callBackNow, dataReaderHeight))
                                                return (txResult, blockTime != null
                                                    ? "This TX had passed by its block's time and can no longer be called back."
                                                    : "This TX has already passed and can no longer be called back.");
                                            payment = rTx;
                                        }
                                        if (CallBackCostRefusal(txRequest, from.Balance, blockHeight, payment) is { } costsTooMuch)
                                            return (txResult, costsTooMuch);
                                    }

                                    if (function == "Recover()")
                                    {
                                        runReserveCheck = false;
                                        if (reserveRulesActive)
                                        {
                                            // Item 3: every recovery check below sits under "both strings non-empty"; with an
                                            // empty RecoverySigScript nothing ran, and a missing SignatureTime threw into the
                                            // catch at the end of this block, which swallowed it.
                                            var sigTimeToken = jobj["SignatureTime"];
                                            if (string.IsNullOrEmpty(jobj["RecoveryAddress"]?.ToObject<string?>())
                                                || string.IsNullOrEmpty(jobj["RecoverySigScript"]?.ToObject<string?>())
                                                || sigTimeToken == null || sigTimeToken.Type == JTokenType.Null)
                                                return (txResult, "Recover() requires RecoveryAddress, RecoverySigScript and SignatureTime.");
                                        }
                                        string recoveryAddress = jobj["RecoveryAddress"].ToObject<string>();
                                        string recoverySigScript = jobj["RecoverySigScript"].ToObject<string>();
                                        long sigTime = jobj["SignatureTime"].ToObject<long>();

                                        if (!string.IsNullOrEmpty(recoveryAddress) && !string.IsNullOrEmpty(recoverySigScript))
                                        {
                                            if (ClockRules.RecoverExpired(sigTime, blockTime))
                                                return (txResult, "Recover request has expired.");

                                            var stateRec = StateData.GetSpecificAccountStateTrei(txRequest.FromAddress);

                                            if (stateRec == null) 
                                                return (txResult, "State record cannot be null.");
                                            
                                            if (stateRec.RecoveryAccount == null)
                                                return (txResult, $"Reserve account does not have a recovery address.");

                                            if(stateRec.RecoveryAccount != recoveryAddress)
                                                return (txResult, $"Reserve account state record does not match the tx record.");

                                            // The recovery key signs the tokens the recovery names too (from RecoveryTokensNamedHeight).
                                            var (named, tokensRefusal) = RecoveryTokens.Read(jobj, blockHeight ?? ((Globals.LastBlock?.Height ?? 0) + 1));
                                            if (tokensRefusal != null)
                                                return (txResult, tokensRefusal);
                                            string message = RecoveryTokens.SignedMessage(sigTime, recoveryAddress, txRequest.FromAddress, named);

                                            var sigVerify = SignatureService.VerifySignature(recoveryAddress, message, recoverySigScript);

                                            if(!sigVerify)
                                                return (txResult, $"Recovery account signature did not verify.");
                                        }
                                    }
                                }
                            }
                        }
                        catch
                        {
                            // Item 3: a RESERVE transaction this block could not read is refused from the height (it was
                            // swallowed, so a Recover() with no SignatureTime passed with every recovery check skipped).
                            if (reserveRulesActive)
                                return (txResult, "Reserve transaction not formatted properly.");
                        }
                    }

                }
            }

            // VBTC V2 Contract Creation - Consensus-level validation
            // Ensures the contract hasn't already been minted, the data is well-formed,
            // and the minter has sufficient balance.
            if (txRequest.TransactionType == TransactionType.VBTC_V2_CONTRACT_CREATE)
            {
                var txData = txRequest.Data;
                if (txData != null)
                {
                    try
                    {
                        // Parse SC data — MintSmartContractTx creates JArray with Mint() function
                        string scUID = "";
                        string function = "";
                        if (ConsensusData.IsStrict(dataReaderHeight))
                        {
                            // Read by the strict reader, as the mint dispatcher reads it in state application.
                            var call = LedgerIntegrityRules.DispatchedCall(txData, dataReaderHeight);
                            function = call.Function ?? "";
                            scUID = call.ContractUID ?? "";
                        }
                        else try
                        {
                            var scDataArray = ConsensusData.ParseArrayNoDates(txData, dataReaderHeight);
                            if (scDataArray != null && scDataArray.Count > 0)
                            {
                                var scData = scDataArray[0];
                                function = (string?)scData["Function"] ?? "";
                                scUID = (string?)scData["ContractUID"] ?? "";
                            }
                        }
                        catch
                        {
                            // Try JObject fallback
                            var jobj = ConsensusData.ParseObjectNoDates(txData, dataReaderHeight);
                            function = jobj["Function"]?.ToObject<string>() ?? "";
                            scUID = jobj["ContractUID"]?.ToObject<string>() ?? "";
                        }

                        if (string.IsNullOrEmpty(scUID))
                            return (txResult, "ContractUID cannot be null for vBTC V2 contract creation.");

                        if (function != "Mint()")
                            return (txResult, $"Invalid function for vBTC V2 contract creation. Expected: Mint(), Got: {function}");

                        // Duplicate check: ensure this SC hasn't already been minted
                        var scStateTreiRec = SmartContractStateTrei.GetSmartContractState(scUID);
                        if (scStateTreiRec != null)
                            return (txResult, LedgerIntegrityRules.VaultAlreadyMinted);

                        // VX-02: same body binding as the generic Mint() path — this type is applied by
                        // the same StateData mint dispatcher.
                        var v2Body = SmartContractDeployBinding.ReadPayload(txData, dataReaderHeight).Data;
                        var v2BindingError = SmartContractDeployBinding.Validate(v2Body, scUID, txRequest.FromAddress, isTokenDeploy: false, out _);
                        if (v2BindingError != null)
                            return (txResult, v2BindingError);
                    }
                    catch (Exception ex)
                    {
                        ErrorLogUtility.LogError($"Failed to validate VBTC_V2_CONTRACT_CREATE transaction: {ex}",
                            "TransactionValidatorService.VerifyTX()");
                        return (txResult, "Failed to validate vBTC V2 contract creation transaction.");
                    }
                }
                else
                {
                    return (txResult, "Transaction data cannot be null for vBTC V2 contract creation.");
                }
            }

            // VBTC V2 Transfer - Consensus-level validation
            // Validates sender binding, positive amount, and balance checks.
            if (txRequest.TransactionType == TransactionType.VBTC_V2_TRANSFER)
            {
                var txData = txRequest.Data;
                if (txData != null)
                {
                    try
                    {
                        var jobj = ConsensusData.ParseObject(txData, dataReaderHeight);

                        // vBTC V2 multi-contract transfer: one TX debiting N contracts (Inputs
                        // array) to a single recipient. Height-gated on BOTH validation (here) and
                        // state apply (StateData): before the gate every node — old or new —
                        // ignores Function and treats the TX by its single-shape top-level fields,
                        // so a pure multi Data (no ContractUID) is deterministically rejected below
                        // and a hybrid Data (multi Function PLUS valid single fields) validates as
                        // a single transfer, exactly like old nodes. Gating only one side would let
                        // a hybrid TX validate one way and apply the other in a mixed-fleet window.
                        var vbtcV2Function = jobj["Function"]?.ToObject<string>();
                        var multiGateHeight = blockHeight ?? (Globals.LastBlock.Height + 1);
                        if (vbtcV2Function == Bitcoin.Services.VBTCService.MultiTransferFunction && multiGateHeight >= Globals.V2TransferMultiHeight)
                        {
                            var fromAddressMulti = jobj["FromAddress"]?.ToObject<string>();
                            var toAddressMulti = jobj["ToAddress"]?.ToObject<string>();
                            var totalAmountMulti = jobj["TotalAmount"]?.ToObject<decimal?>();
                            var multiInputs = jobj["Inputs"] is { } inputsToken ? ConsensusData.ToObject<List<VBTCV2MultiTransferInput>>(inputsToken, dataReaderHeight) : null;

                            // Hybrid hygiene: post-gate a multi TX must not also carry the single
                            // shape, so it can never be interpreted two ways.
                            if (jobj["ContractUID"] != null)
                                return (txResult, "Multi-contract vBTC transfer must not contain a top-level ContractUID.");

                            if (string.IsNullOrEmpty(fromAddressMulti) || string.IsNullOrEmpty(toAddressMulti))
                                return (txResult, "FromAddress/ToAddress cannot be null for multi-contract vBTC transfer.");

                            // The ledger debits tx.FromAddress and credits tx.ToAddress (signed,
                            // authoritative) — Data must match them, same anti-spoof rule as single.
                            if (txRequest.FromAddress != fromAddressMulti)
                                return (txResult, "From address in data must match transaction FromAddress for multi-contract vBTC transfer.");

                            if (txRequest.ToAddress != toAddressMulti)
                                return (txResult, "To address in data must match transaction ToAddress for multi-contract vBTC transfer.");

                            // The reserve lifecycle (deferred apply, callback, recovery) is keyed on
                            // the single-contract shape — xRBX senders cannot use multi.
                            if (txRequest.FromAddress.StartsWith("xRBX"))
                                return (txResult, "Reserve accounts cannot use multi-contract vBTC transfers. Send from a single contract instead.");

                            // Shielded recipients would strand the transparent ledger credit.
                            if (toAddressMulti.StartsWith(VerifiedXCore.Privacy.ShieldedAddressConstants.Prefix, StringComparison.Ordinal))
                                return (txResult, "Multi-contract vBTC transfers cannot send to a shielded address.");

                            if (multiInputs == null || !multiInputs.Any())
                                return (txResult, "Inputs cannot be empty for multi-contract vBTC transfer.");

                            if (multiInputs.Count > Bitcoin.Services.VBTCService.MaxMultiTransferInputs)
                                return (txResult, $"Multi-contract vBTC transfer exceeds the maximum of {Bitcoin.Services.VBTCService.MaxMultiTransferInputs} inputs.");

                            // Duplicate SCUIDs would let each input pass an individual balance
                            // check while jointly overspending the contract.
                            if (LedgerIntegrityRules.HasDuplicateContract(multiInputs.Select(x => x.SCUID)))
                                return (txResult, "Multi-contract vBTC transfer inputs must reference distinct contracts.");

                            decimal multiInputSum = 0M;
                            foreach (var input in multiInputs)
                            {
                                if (string.IsNullOrEmpty(input.SCUID))
                                    return (txResult, "Input SCUID cannot be null for multi-contract vBTC transfer.");
                                if (input.Amount <= 0)
                                    return (txResult, "Input amounts must be greater than zero for multi-contract vBTC transfer.");
                                if (input.Amount != Math.Round(input.Amount, 8))
                                    return (txResult, "Input amounts cannot have more than 8 decimal places for multi-contract vBTC transfer.");
                                multiInputSum += input.Amount;
                            }

                            if (!totalAmountMulti.HasValue || totalAmountMulti.Value != multiInputSum)
                                return (txResult, "TotalAmount must equal the sum of input amounts for multi-contract vBTC transfer.");

                            // Per-input balance semantics identical to N single transfers (no
                            // pendingReserveOut term — xRBX senders are rejected above).
                            foreach (var input in multiInputs)
                            {
                                var scStateMulti = SmartContractStateTrei.GetSmartContractState(input.SCUID);
                                if (scStateMulti == null)
                                    return (txResult, $"vBTC V2 contract not found in state trei: {input.SCUID}");

                                // VX-01: the tokenization ledger may only be operated on a vBTC V2 contract.
                                if (!Bitcoin.Services.VBTCService.IsVbtcV2Contract(scStateMulti))
                                    return (txResult, $"Contract {input.SCUID} is not a vBTC V2 contract.");

                                bool isOwnerMulti = txRequest.FromAddress == scStateMulti.OwnerAddress;
                                decimal ledgerBalanceMulti = 0M;
                                ledgerBalanceMulti = VerifiedXCore.Bitcoin.Attestation.VaultLedgerStore.Balance(scStateMulti, txRequest.FromAddress);

                                if (isOwnerMulti)
                                {
                                    // Owner ledger: full sum + completed-withdrawal add-back, plus the
                                    // live deposit balance — same formula as the single shape.
                                    ledgerBalanceMulti = Bitcoin.Services.VBTCService.GetOwnerLedgerBalance(scStateMulti, txRequest.FromAddress, blockHeight ?? Bitcoin.Services.VBTCService.NextBlockHeight);

                                    var depositMulti = await VbtcOwnerDeposit.CheckAsync(() => Bitcoin.Services.VBTCService.ResolveDepositAddress(scStateMulti, null),
                                        input.Amount - ledgerBalanceMulti, blockDownloads, blockVerify, scStateMulti.SmartContractUID, blockHeight ?? Bitcoin.Services.VBTCService.NextBlockHeight); // fund-loss audit item 8
                                    if (depositMulti.Status == OwnerDepositStatus.Unverifiable)
                                        return (txResult, $"{VbtcOwnerDeposit.UnverifiableReason} (contract {input.SCUID})");
                                    decimal depositBalanceMulti = depositMulti.DepositBalance;

                                    if (depositBalanceMulti + ledgerBalanceMulti < input.Amount && depositMulti.Status != OwnerDepositStatus.Trusted)
                                    {
                                        // At block verification, trust the crafter's ElectrumX check —
                                        // same owner-branch rule as the single shape.
                                        if (!VbtcOwnerDeposit.LeftToTheProducer(depositMulti, blockVerify))
                                            return (txResult, $"Insufficient vBTC balance (owner) for transfer input {input.SCUID}. Available: {depositBalanceMulti + ledgerBalanceMulti}, Requested: {input.Amount}");
                                    }
                                }
                                else
                                {
                                    if (!VerifiedXCore.Bitcoin.Attestation.VaultLedgerStore.HasRows(scStateMulti))
                                        return (txResult, $"No vBTC balance found for {txRequest.FromAddress} in contract {input.SCUID}.");

                                    if (ledgerBalanceMulti < input.Amount)
                                        return (txResult, $"Insufficient vBTC balance for transfer input {input.SCUID}. Available: {ledgerBalanceMulti}, Requested: {input.Amount}");
                                }
                            }
                        }
                        else
                        {
                            var scUID = jobj["ContractUID"]?.ToObject<string>();
                            var fromAddress = jobj["FromAddress"]?.ToObject<string>();
                            var toAddress = jobj["ToAddress"]?.ToObject<string>();
                            var amount = jobj["Amount"]?.ToObject<decimal?>();

                            if (string.IsNullOrEmpty(scUID))
                                return (txResult, "ContractUID cannot be null for vBTC V2 transfer.");

                            if (string.IsNullOrEmpty(fromAddress))
                                return (txResult, "FromAddress cannot be null for vBTC V2 transfer.");

                            if (string.IsNullOrEmpty(toAddress))
                                return (txResult, "ToAddress cannot be null for vBTC V2 transfer.");

                            // Sender binding: tx.Data.FromAddress MUST match tx.FromAddress
                            if (txRequest.FromAddress != fromAddress)
                                return (txResult, "From address in data must match transaction FromAddress for vBTC V2 transfer.");

                            // Amount validation (VX-01: shared rule — positive, at most 8 decimal places,
                            // matching the multi-contract transfer shape)
                            var transferAmountError = Bitcoin.Services.VBTCService.GetVbtcAmountError(amount, "vBTC V2 transfer");
                            if (transferAmountError != null)
                                return (txResult, transferAmountError);

                            // Recipient binding: the ledger credits tx.ToAddress, so the validated
                            // Data.ToAddress must be the same address — otherwise sentinel recipients
                            // like "Reserve_Base" slip past the generic address check and burn funds.
                            if (txRequest.ToAddress != toAddress)
                                return (txResult, "To address in data must match transaction ToAddress for vBTC V2 transfer.");

                            // Reserve (xRBX) rules: a reserve address may hold vBTC, and its only
                            // permitted vBTC operation is sending it back to a normal VFX address
                            // (full reserve lifecycle: unlock delay, callback, recovery).
                            if (txRequest.FromAddress.StartsWith("xRBX"))
                            {
                                if (toAddress.StartsWith("xRBX"))
                                    return (txResult, "Reserve accounts cannot send vBTC to another Reserve Account.");
                                // Strict base58 VFX validation — no ADNR-name resolution (node-dependent →
                                // divergence) and no shielded destinations (funds would strand in the
                                // transparent ledger, unspendable).
                                if (toAddress.StartsWith(VerifiedXCore.Privacy.ShieldedAddressConstants.Prefix, StringComparison.Ordinal) ||
                                    !AddressValidateUtility.ValidateRBXAddress(toAddress))
                                    return (txResult, "vBTC held by a Reserve Account can only be sent to a valid normal VFX address.");

                                // Single-flight: one in-flight reserve exit per (sender, contract).
                                // Deterministic at both mempool admission and block verify (rows are
                                // written at block-apply on every node) and closes the multi-block
                                // overspend window the owner-branch blockVerify deposit-trust allows.
                                if (ReserveTransactions.GetPendingVBTCTransferTotal(txRequest.FromAddress, scUID, txRequest.Hash) > 0)
                                    return (txResult, $"A reserve vBTC transfer is already pending for contract {scUID}. Wait for it to finalize or call it back.");

                                // Same-block defense: reject if another reserve V2 transfer for this
                                // sender+contract is already waiting in the mempool.
                                // MEMPOOL-ADMISSION ONLY — mempool contents are per-node, so this
                                // must NEVER run at block verification or a node still holding the
                                // losing duplicate would reject a block its peers accept (chain
                                // split). Determinism is covered by the DB single-flight above and
                                // the same-contract sibling check in BlockValidatorService.
                                if (!blockVerify && !blockDownloads)
                                {
                                    var vbtcMempool = TransactionData.GetPool();
                                    var pendingReserveSends = vbtcMempool.Query().Where(x =>
                                        x.TransactionType == TransactionType.VBTC_V2_TRANSFER &&
                                        x.FromAddress == txRequest.FromAddress &&
                                        x.Hash != txRequest.Hash).ToList();
                                    foreach (var existingReserveTx in pendingReserveSends)
                                    {
                                        try
                                        {
                                            var existingData = ConsensusData.ParseObjectNoDates(existingReserveTx.Data, dataReaderHeight);
                                            if (existingData["ContractUID"]?.ToObject<string>() == scUID)
                                                return (txResult, $"A reserve vBTC transfer for contract {scUID} is already pending in the mempool.");
                                        }
                                        catch { }
                                    }
                                }
                            }

                            // Balance validation for both owner and non-owner
                            var scStateTreiRec = SmartContractStateTrei.GetSmartContractState(scUID);

                            // VX-01: the tokenization ledger may only be operated on a vBTC V2 contract.
                            if (scStateTreiRec != null && !Bitcoin.Services.VBTCService.IsVbtcV2Contract(scStateTreiRec))
                                return (txResult, $"Contract {scUID} is not a vBTC V2 contract.");

                            if (scStateTreiRec != null)
                            {
                                bool isOwner = fromAddress == scStateTreiRec.OwnerAddress;

                                decimal ledgerBalance = 0M;
                                ledgerBalance = VerifiedXCore.Bitcoin.Attestation.VaultLedgerStore.Balance(scStateTreiRec, fromAddress);

                                // Reserve sends defer the ledger debit until unlock — subtract in-flight
                                // pending amounts so the balance can't be spent twice during the window.
                                decimal pendingReserveOut = fromAddress.StartsWith("xRBX")
                                    ? ReserveTransactions.GetPendingVBTCTransferTotal(fromAddress, scUID, txRequest.Hash)
                                    : 0M;

                                if (isOwner)
                                {
                                    // Owner ledger: full sum + completed-withdrawal add-back. Transfer debits and
                                    // bridge locks stay debited; only withdrawal burns (already reflected in the
                                    // ElectrumX deposit balance) are cancelled out.
                                    ledgerBalance = Bitcoin.Services.VBTCService.GetOwnerLedgerBalance(scStateTreiRec, fromAddress, blockHeight ?? Bitcoin.Services.VBTCService.NextBlockHeight);

                                    // Owner: deposit address balance (Electrum, never for mined blocks) plus ledger.
                                    var deposit = await VbtcOwnerDeposit.CheckAsync(() => Bitcoin.Services.VBTCService.ResolveDepositAddress(scStateTreiRec, null),
                                        amount.Value - ledgerBalance + pendingReserveOut, blockDownloads, blockVerify, scStateTreiRec.SmartContractUID, blockHeight ?? Bitcoin.Services.VBTCService.NextBlockHeight); // fund-loss audit item 8
                                    if (deposit.Status == OwnerDepositStatus.Unverifiable)
                                        return (txResult, VbtcOwnerDeposit.UnverifiableReason);
                                    decimal depositBalance = deposit.DepositBalance;

                                    decimal ownerBalance = depositBalance + ledgerBalance - pendingReserveOut;
                                    if (ownerBalance < amount.Value && deposit.Status != OwnerDepositStatus.Trusted)
                                    {
                                        // During block verification, skip deposit balance check for owner.
                                        // The block crafter already verified via ElectrumX during mempool admission.
                                        // (Not for a vault whose Bitcoin is attested: that is checked here.)
                                        if (VbtcOwnerDeposit.LeftToTheProducer(deposit, blockVerify))
                                        {
                                            // Trust the block crafter's ElectrumX verification
                                        }
                                        else
                                        {
                                            return (txResult, $"Insufficient vBTC balance (owner) for transfer. Available: {ownerBalance} (deposit: {depositBalance}, ledger: {ledgerBalance}), Requested: {amount.Value}");
                                        }
                                    }
                                }
                                else
                                {
                                    // Non-owner: just ledger balance (minus in-flight reserve sends)
                                    if (ledgerBalance - pendingReserveOut < amount.Value)
                                        return (txResult, $"Insufficient vBTC balance for transfer. Available: {ledgerBalance - pendingReserveOut}, Requested: {amount.Value}");

                                    if (!VerifiedXCore.Bitcoin.Attestation.VaultLedgerStore.HasRows(scStateTreiRec))
                                        return (txResult, $"No vBTC balance found for {fromAddress} in contract {scUID}.");
                                }
                            }
                            else
                            {
                                return (txResult, $"vBTC V2 contract not found in state trei: {scUID}");
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        ErrorLogUtility.LogError($"Failed to validate VBTC_V2_TRANSFER transaction: {ex}",
                            "TransactionValidatorService.VerifyTX()");
                        return (txResult, "Failed to validate vBTC V2 transfer transaction.");
                    }
                }
                else
                {
                    return (txResult, "Transaction data cannot be null for vBTC V2 transfer.");
                }
            }

            // VBTC V2 Validator Registration
            if (txRequest.TransactionType == TransactionType.VBTC_V2_VALIDATOR_REGISTER)
            {
                if (ValidatorTxRateRefusal(txRequest, dataReaderHeight, proposalReceipts) is { } tooSoon)
                    return (txResult, tooSoon);
                var txData = txRequest.Data;
                if (txData != null)
                {
                    try
                    {
                        var jobj = ConsensusData.ParseObjectNoDates(txData, dataReaderHeight);
                        var validatorAddress = jobj["ValidatorAddress"]?.ToObject<string>();
                        var ipAddress = jobj["IPAddress"]?.ToObject<string>();
                        if (DeclaredS3CRefusal(jobj, dataReaderHeight) is { } s3cRefusal)
                            return (txResult, s3cRefusal);
                        
                        if (string.IsNullOrEmpty(validatorAddress) || string.IsNullOrEmpty(ipAddress))
                            return (txResult, "Validator address and IP address cannot be null.");
                        
                        // FIND-007 Fix: Validate IP address to prevent SSRF attacks
                        if (!InputValidationHelper.ValidateValidatorIPAddress(ipAddress, out string ipValidationError))
                        {
                            ErrorLogUtility.LogError($"FIND-007 Security: Invalid validator IP address rejected. Address: {validatorAddress}, IP: {ipAddress}, Error: {ipValidationError}", 
                                "TransactionValidatorService.VerifyTX()");
                            return (txResult, $"Invalid validator IP address: {ipValidationError}");
                        }
                        
                        if (txRequest.FromAddress != validatorAddress)
                            return (txResult, "From address must match validator address.");
                        
                        if (txRequest.ToAddress != validatorAddress)
                            return (txResult, "To address must match validator address (self-transaction).");
                        
                        // The key shares are sealed to: it must be the validator's own. One that is not had every honest
                        // dealer of each ceremony refuse Round 2 and be dropped (fifth review, round 13).
                        if ((blockHeight ?? (Globals.LastBlock.Height + 1)) >= Globals.PathAuditRulesHeight
                            && !FrostKeyIsOwn(jobj["FrostPublicKey"], validatorAddress, required: true))
                            return (txResult, "FrostPublicKey must be the validator's own public key.");

                        if (RegisteredBaseAddressRefusal(jobj, blockHeight, txRequest.Signature) is { } baseRefusal)
                            return (txResult, baseRefusal);

                        if (ValidatorBond.InExitWaitRefusal(validatorAddress, blockHeight ?? (Globals.LastBlock.Height + 1)) is { } registerInWait)
                            return (txResult, registerInWait);

                        if (ValidatorBond.SpansFullRefusal(validatorAddress, blockHeight ?? (Globals.LastBlock.Height + 1)) is { } registerSpansFull)
                            return (txResult, registerSpansFull);

                        // From the burn height a slashed address is ejected for good: no registration or heartbeat starts it again.
                        if (ValidatorBond.SlashedRefusal(validatorAddress, blockHeight ?? (Globals.LastBlock.Height + 1)) is { } registerSlashed)
                            return (txResult, registerSlashed);

                        if (txRequest.Fee != 0M)
                            return (txResult, "Validator registration must be a free transaction (Fee = 0).");
                        
                        if (txRequest.Amount != 0M)
                            return (txResult, "Validator registration cannot have an amount.");
                        
                        // Anti-spam check: Ensure validator doesn't already have an active record.
                        // Exception: if the existing record's RegisterTransactionHash matches this TX hash,
                        // it means this TX was already processed into a block but not yet cleaned from mempool.
                        // From the rules' height, the set as of the block before this one (the tip-based lookup answered
                        // "nobody" on a node catching up). Before it, the lookup earlier builds made, exactly: the set as
                        // of the block before is stricter on a replay than they were, and must not refuse a block they took.
                        var registrySetHeight = Bitcoin.Services.VBTCValidatorRegistry.SetHeightFor(blockHeight);
                        var existingValidator = registrySetHeight + 1 >= Globals.PathAuditRulesHeight
                            ? Bitcoin.Services.VBTCValidatorRegistry.GetValidatorAt(validatorAddress, registrySetHeight)
                            : Bitcoin.Services.VBTCValidatorRegistry.GetValidator(validatorAddress);
                        if (existingValidator != null && existingValidator.IsActive
                            && existingValidator.RegisterTransactionHash != txRequest.Hash)
                            return (txResult, "Validator already has an active registration. Cannot register again.");
                        
                        // Ensure validator has minimum balance (5000 VFX)
                        if (from != null && from.Balance < ValidatorService.ValidatorRequiredAmount())
                            return (txResult, $"Insufficient balance for validator registration. Minimum required: {ValidatorService.ValidatorRequiredAmount()} VFX");
                    }
                    catch (Exception ex)
                    {
                        ErrorLogUtility.LogError($"Failed to validate VBTC_V2_VALIDATOR_REGISTER transaction: {ex}", 
                            "TransactionValidatorService.VerifyTX()");
                        return (txResult, "Failed to validate validator registration transaction.");
                    }
                }
                else
                {
                    return (txResult, "Transaction data cannot be null for validator registration.");
                }
            }

            // VBTC V2 Validator Exit
            if (txRequest.TransactionType == TransactionType.VBTC_V2_VALIDATOR_EXIT)
            {
                var txData = txRequest.Data;
                if (txData != null)
                {
                    try
                    {
                        var jobj = ConsensusData.ParseObjectNoDates(txData, dataReaderHeight);
                        var validatorAddress = jobj["ValidatorAddress"]?.ToObject<string>();
                        
                        if (string.IsNullOrEmpty(validatorAddress))
                            return (txResult, "Validator address cannot be null.");
                        
                        if (txRequest.FromAddress != validatorAddress)
                            return (txResult, "From address must match validator address.");
                        
                        if (txRequest.ToAddress != validatorAddress)
                            return (txResult, "To address must match validator address (self-transaction).");
                        
                        if (txRequest.Fee != 0M)
                            return (txResult, "Validator exit must be a free transaction (Fee = 0).");
                        
                        if (txRequest.Amount != 0M)
                            return (txResult, "Validator exit cannot have an amount.");
                        
                        var exitHeight = blockHeight ?? ((Globals.LastBlock?.Height ?? 0) + 1);
                        if (ValidatorBond.TransactionRulesActive(exitHeight))
                        {
                            // Under the bond an exit is what unlocks a stake, so it must be open to every bonded
                            // validator, also one that went quiet long ago and is no longer listed as active; and it
                            // is judged from chain state, not from this node's scan of recent blocks.
                            var bond = ValidatorBond.Row(validatorAddress);
                            if (bond == null) return (txResult, "This address has no validator bond. Nothing to exit.");
                            if (bond.ExitHeight != 0) return (txResult, $"This validator exited at block {bond.ExitHeight}; its stake unlocks at {ValidatorBond.UnlockWords(bond)}.");
                            if (ValidatorSeats.ExitRefusal(validatorAddress, exitHeight) is { } leaveRefusal) return (txResult, leaveRefusal);
                        }
                        else
                        {
                            // Ensure validator actually has an active registration. Read from the committed blocks up
                            // to the one before this transaction's block, which is what a node at the tip always read.
                            // The lookup used here before answers "nobody" on a node that is still catching up, so
                            // such a node refused a block carrying an exit that the rest of the network had accepted
                            // and could not pass that height (second path audit, 14 October 2026).
                            var existingValidator = Bitcoin.Services.VBTCValidatorRegistry.GetActiveValidatorsAt(exitHeight - 1)
                                .FirstOrDefault(x => x.ValidatorAddress == validatorAddress);
                            if (existingValidator == null || !existingValidator.IsActive)
                                return (txResult, "Validator does not have an active registration. Cannot exit.");
                        }
                    }
                    catch (Exception ex)
                    {
                        ErrorLogUtility.LogError($"Failed to validate VBTC_V2_VALIDATOR_EXIT transaction: {ex}", 
                            "TransactionValidatorService.VerifyTX()");
                        return (txResult, "Failed to validate validator exit transaction.");
                    }
                }
                else
                {
                    return (txResult, "Transaction data cannot be null for validator exit.");
                }
            }

            // VBTC V2 Validator Heartbeat (Reactivation / IP Update)
            // Used when a validator comes back online after being marked inactive,
            // or when the validator's IP address has changed since last registration.
            if (txRequest.TransactionType == TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT)
            {
                if (ValidatorTxRateRefusal(txRequest, dataReaderHeight, proposalReceipts) is { } tooSoon)
                    return (txResult, tooSoon);
                var txData = txRequest.Data;
                if (txData != null)
                {
                    try
                    {
                        var jobj = ConsensusData.ParseObjectNoDates(txData, dataReaderHeight);
                        var validatorAddress = jobj["ValidatorAddress"]?.ToObject<string>();
                        var ipAddress = jobj["IPAddress"]?.ToObject<string>();
                        if (DeclaredS3CRefusal(jobj, dataReaderHeight) is { } s3cRefusal)
                            return (txResult, s3cRefusal);

                        if (string.IsNullOrEmpty(validatorAddress) || string.IsNullOrEmpty(ipAddress))
                            return (txResult, "Validator address and IP address cannot be null.");

                        // FIND-007: Validate IP address to prevent SSRF attacks
                        if (!InputValidationHelper.ValidateValidatorIPAddress(ipAddress, out string ipValidationError))
                        {
                            ErrorLogUtility.LogError($"FIND-007 Security: Invalid validator IP address rejected in HEARTBEAT. Address: {validatorAddress}, IP: {ipAddress}, Error: {ipValidationError}",
                                "TransactionValidatorService.VerifyTX()");
                            return (txResult, $"Invalid validator IP address: {ipValidationError}");
                        }

                        if (txRequest.FromAddress != validatorAddress)
                            return (txResult, "From address must match validator address.");

                        if (txRequest.ToAddress != validatorAddress)
                            return (txResult, "To address must match validator address (self-transaction).");

                        if ((blockHeight ?? (Globals.LastBlock.Height + 1)) >= Globals.PathAuditRulesHeight
                            && !FrostKeyIsOwn(jobj["FrostPublicKey"], validatorAddress, required: false))
                            return (txResult, "FrostPublicKey must be the validator's own public key.");

                        if (RegisteredBaseAddressRefusal(jobj, blockHeight, txRequest.Signature) is { } baseRefusal)
                            return (txResult, baseRefusal);

                        if (ValidatorBond.InExitWaitRefusal(validatorAddress, blockHeight ?? (Globals.LastBlock.Height + 1)) is { } heartbeatInWait)
                            return (txResult, heartbeatInWait);

                        if (ValidatorBond.SpansFullRefusal(validatorAddress, blockHeight ?? (Globals.LastBlock.Height + 1)) is { } heartbeatSpansFull)
                            return (txResult, heartbeatSpansFull);

                        // From the burn height a slashed address is ejected for good: no registration or heartbeat starts it again.
                        if (ValidatorBond.SlashedRefusal(validatorAddress, blockHeight ?? (Globals.LastBlock.Height + 1)) is { } heartbeatSlashed)
                            return (txResult, heartbeatSlashed);

                        if (txRequest.Fee != 0M)
                            return (txResult, "Validator heartbeat must be a free transaction (Fee = 0).");

                        if (txRequest.Amount != 0M)
                            return (txResult, "Validator heartbeat cannot have an amount.");

                        // Ensure validator has minimum balance (5000 VFX)
                        if (from != null && from.Balance < ValidatorService.ValidatorRequiredAmount())
                            return (txResult, $"Insufficient balance for validator heartbeat. Minimum required: {ValidatorService.ValidatorRequiredAmount()} VFX");
                    }
                    catch (Exception ex)
                    {
                        ErrorLogUtility.LogError($"Failed to validate VBTC_V2_VALIDATOR_HEARTBEAT transaction: {ex}",
                            "TransactionValidatorService.VerifyTX()");
                        return (txResult, "Failed to validate validator heartbeat transaction.");
                    }
                }
                else
                {
                    return (txResult, "Transaction data cannot be null for validator heartbeat.");
                }
            }

            // FIND-002 FIX: VBTC V2 Withdrawal Request - Consensus-level validation
            if (txRequest.TransactionType == TransactionType.VBTC_V2_WITHDRAWAL_REQUEST)
            {
                var txData = txRequest.Data;
                if (txData != null)
                {
                    try
                    {
                        var jobj = ConsensusData.ParseObjectNoDates(txData, dataReaderHeight);

                        // vBTC V2 multi-contract withdrawal request: ONE TX opening a withdrawal
                        // across N contracts (Inputs array) to a single Bitcoin destination, each
                        // paid out later by its own Bitcoin transaction. Dispatch keys on Function
                        // alone, on BOTH validation (here) and state apply (StateData) — NOT
                        // height-gated, by decision: the fleet is upgraded together, so the first
                        // mined multi request is simply a hard requirement that every node runs a
                        // binary that knows this Function (an older binary rejects the shape with
                        // the single-shape "Missing required fields" error and forks).
                        var vbtcWdFunction = jobj["Function"]?.ToObject<string>();
                        if (vbtcWdFunction == Bitcoin.Services.VBTCService.MultiWithdrawalFunction)
                        {
                            var (multiOk, multiReason) = await ValidateVbtcV2MultiWithdrawalRequest(
                                txRequest, jobj, blockHeight, blockDownloads, blockVerify);
                            if (!multiOk)
                                return (txResult, multiReason);
                        }
                        else
                        {
                            var scUID = jobj["ContractUID"]?.ToObject<string>();
                            var btcAddress = jobj["BTCAddress"]?.ToObject<string>();
                            var amount = jobj["Amount"]?.ToObject<decimal?>();
                            var feeRate = jobj["FeeRate"]?.ToObject<int?>();

                            // FIND-002 FIX: Use tx.FromAddress as the requester (IGNORE tx.Data.OwnerAddress)
                            var requesterAddress = txRequest.FromAddress;

                            // Reserve-held vBTC is locked: its only exit is a V2 transfer back to a
                            // normal VFX address. BTC withdrawals from a reserve address are denied.
                            if (requesterAddress.StartsWith("xRBX"))
                                return (txResult, "Reserve accounts cannot request BTC withdrawals. Move the vBTC to a normal VFX address first.");

                            if (string.IsNullOrEmpty(scUID) || string.IsNullOrEmpty(btcAddress) ||
                                !amount.HasValue || !feeRate.HasValue)
                                return (txResult, "Missing required fields for withdrawal request (ContractUID, BTCAddress, Amount, FeeRate).");

                            // VX-01: presence is not validity. The balance gate below is the only other
                            // quantitative check, and "balance < amount" is false for every negative
                            // amount — the escrow apply then negated it into an unbacked credit (mint).
                            // Same rule as the transfer and multi-withdrawal shapes.
                            var wdAmountError = Bitcoin.Services.VBTCService.GetVbtcAmountError(amount, "vBTC V2 withdrawal request");
                            if (wdAmountError != null)
                                return (txResult, wdAmountError);

                            if (feeRate.Value <= 0)
                                return (txResult, "FeeRate must be greater than zero for vBTC V2 withdrawal request.");

                            // VbtcWithdrawalConcurrencyHeight: fee floor on; the contract lock, the repeat cooldown
                            // and the per-contract mempool guard off (escrow + SameBlockDebitGuard bound what one
                            // holder can have open, so a request no longer blocks other holders).
                            var wdConcurrencyActive = Bitcoin.Services.VBTCService.WithdrawalConcurrencyActive(blockHeight ?? ((Globals.LastBlock?.Height ?? 0) + 1));
                            if (wdConcurrencyActive)
                            {
                                var floorError = Bitcoin.Services.VBTCService.GetWithdrawalFeeFloorError(amount.Value, feeRate.Value, "vBTC V2 withdrawal request");
                                if (floorError != null)
                                    return (txResult, floorError);
                            }

                            // Validate contract exists via state trei (available on ALL nodes, not just local)
                            var scState = SmartContractStateTrei.GetSmartContractState(scUID);
                            if (scState == null)
                                return (txResult, $"vBTC V2 contract not found in state trei: {scUID}");

                            // VX-01: the tokenization ledger may only be operated on a vBTC V2 contract;
                            // any minted smart contract used to be accepted as a withdrawal target.
                            if (!Bitcoin.Services.VBTCService.IsVbtcV2Contract(scState))
                                return (txResult, $"Contract {scUID} is not a vBTC V2 contract.");

                            // Fund-loss audit item 6: a (requester, UniqueId, contract) key under which a request was
                            // already mined cannot be reused (the row store matched on it and reopened the old row).
                            if ((blockHeight ?? ((Globals.LastBlock?.Height ?? 0) + 1)) >= Globals.WithdrawalUniqueIdRulesHeight)
                            {
                                var wdUniqueId = jobj["UniqueId"]?.ToObject<string?>() ?? txRequest.Hash; // the apply's fallback
                                var reuseError = VBTCWithdrawalRequest.UniqueIdReuseError(requesterAddress, wdUniqueId, scUID, txRequest.Hash, blockHeight);
                                if (reuseError != null)
                                    return (txResult, reuseError);
                            }

                            // Both gates below judge at the block's height from WithdrawalGateBlockHeightHeight (tip + 1 at
                            // admission); before it at the height before the block's, the tip it was judged at live.
                            var wdGateHeight = Bitcoin.Services.VBTCService.WithdrawalGateHeight(blockHeight);

                            // S3C §0: per-CONTRACT active-withdrawal gate (was per-user) — rejects if
                            // the contract already has a mined active request (anti-grief expiry inside).
                            // includeLocalOnlyRows: false — consensus must not read rows that exist on
                            // this node only (fork vector; activates at V2WithdrawalExpiryFixHeight).
                            if (!wdConcurrencyActive && VBTCWithdrawalRequest.HasActiveContractRequest(scUID, wdGateHeight, includeLocalOnlyRows: false))
                                return (txResult, $"A withdrawal is already in progress for contract {scUID}; try again once it completes.");

                            // Anti-griefing (V2WithdrawalExpiryFixHeight): a requestor whose previous
                            // request on this contract expired incomplete sits out a cooldown before
                            // requesting again — otherwise one address can relock a shared contract
                            // every 360 blocks indefinitely.
                            if (!wdConcurrencyActive && VBTCWithdrawalRequest.IsRequestorInRepeatCooldown(requesterAddress, scUID, wdGateHeight))
                                return (txResult, $"Requestor {requesterAddress} has a recently expired incomplete withdrawal on contract {scUID} and is in the repeat-request cooldown ({VBTCWithdrawalRequest.REPEAT_REQUEST_COOLDOWN_BLOCKS} blocks).");

                            // S3C §0: per-CONTRACT mempool guard (same-block defense) — reject if ANY
                            // withdrawal request for this contract, from any requester, is already pending.
                            // NEW-08: MEMPOOL ADMISSION ONLY, like the multi loop below — at block verification a
                            // node holding a competing request in its own mempool rejected a block its peers accepted.
                            // In-block duplicates are refused by the block-scoped guard in BlockValidatorService.
                            var mempool = TransactionData.GetPool();
                            var pendingWithdrawals = (!blockVerify && !blockDownloads && !wdConcurrencyActive)
                                ? mempool.Query().Where(x =>
                                    x.TransactionType == TransactionType.VBTC_V2_WITHDRAWAL_REQUEST &&
                                    x.Hash != txRequest.Hash
                                ).ToList()
                                : new List<Transaction>();

                            foreach (var existingTx in pendingWithdrawals)
                            {
                                try
                                {
                                    var existingData = ConsensusData.ParseObjectNoDates(existingTx.Data, dataReaderHeight);
                                    var existingScUID = existingData["ContractUID"]?.ToObject<string>();
                                    if (existingScUID == scUID)
                                    {
                                        return (txResult, $"A withdrawal request for contract {scUID} is already pending in the mempool.");
                                    }
                                }
                                catch { }
                            }

                            // A pending MULTI request carries no top-level ContractUID, so the loop
                            // above cannot see the vaults it already claims. MEMPOOL ADMISSION ONLY
                            // (never at block verify/download): mempool contents are per-node, and a
                            // node holding the losing duplicate must not reject a block its peers
                            // accepted. Post-mine determinism comes from HasActiveContractRequest and
                            // the block-scoped guard in BlockValidatorService.
                            if (!blockVerify && !blockDownloads && !wdConcurrencyActive)
                            {
                                foreach (var existingTx in pendingWithdrawals)
                                {
                                    foreach (var (pendingScUid, _) in Bitcoin.Services.VBTCService.GetVbtcV2WithdrawalOutflows(existingTx))
                                    {
                                        if (pendingScUid == scUID)
                                            return (txResult, $"A withdrawal request for contract {scUID} is already pending in the mempool.");
                                    }
                                }
                            }

                            // Validate balance for requesterAddress (tx.FromAddress) — reuse scState from above
                            if (scState != null)
                            {
                                bool isRequesterOwner = requesterAddress == scState.OwnerAddress;
                                decimal ledgerBalance = 0M;

                                ledgerBalance = VerifiedXCore.Bitcoin.Attestation.VaultLedgerStore.Balance(scState, requesterAddress);

                                decimal totalBalance = ledgerBalance;
                                var deposit = new OwnerDepositCheck(OwnerDepositStatus.NotQueried, 0M);
                                if (isRequesterOwner)
                                {
                                    // Owner ledger: full sum + completed-withdrawal add-back. Transfer debits and
                                    // bridge locks stay debited; only withdrawal burns (already reflected in the
                                    // ElectrumX deposit balance) are cancelled out.
                                    ledgerBalance = Bitcoin.Services.VBTCService.GetOwnerLedgerBalance(scState, requesterAddress, blockHeight ?? Bitcoin.Services.VBTCService.NextBlockHeight);

                                    // Deposit address balance: Electrum is never asked during block validation (the
                                    // owner-shortfall check below is bypassed under blockVerify regardless).
                                    deposit = await VbtcOwnerDeposit.CheckAsync(() => Bitcoin.Services.VBTCService.ResolveDepositAddress(scState, null),
                                        amount.Value - ledgerBalance, blockDownloads, blockVerify, scState.SmartContractUID, blockHeight ?? Bitcoin.Services.VBTCService.NextBlockHeight); // fund-loss audit item 8
                                    if (deposit.Status == OwnerDepositStatus.Unverifiable)
                                        return (txResult, VbtcOwnerDeposit.UnverifiableReason);
                                    totalBalance = deposit.DepositBalance + ledgerBalance;
                                }

                                if (totalBalance < amount.Value && deposit.Status != OwnerDepositStatus.Trusted)
                                {
                                    // During block verification, skip deposit balance check for the owner.
                                    // The block crafter already verified via ElectrumX during mempool admission.
                                    // Deposit balance is external Bitcoin chain state — if ElectrumX is temporarily
                                    // unavailable during block validation, we trust the crafter's prior verification.
                                    // This matches the v1 TransferCoin() pattern where owner balance is not checked.
                                    if (isRequesterOwner && VbtcOwnerDeposit.LeftToTheProducer(deposit, blockVerify))
                                    {
                                        // Trust the block crafter's ElectrumX verification
                                    }
                                    else
                                    {
                                        return (txResult, $"Insufficient vBTC balance. Available: {totalBalance}, Requested: {amount.Value}");
                                    }
                                }
                            }
                            else
                            {
                                return (txResult, $"No vBTC state found for contract {scUID}.");
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        ErrorLogUtility.LogError($"Failed to validate VBTC_V2_WITHDRAWAL_REQUEST transaction: {ex}", 
                            "TransactionValidatorService.VerifyTX()");
                        return (txResult, "Failed to validate vBTC V2 withdrawal request transaction.");
                    }
                }
                else
                {
                    return (txResult, "Transaction data cannot be null for vBTC V2 withdrawal request.");
                }
            }

            // FIND-002 FIX: VBTC V2 Withdrawal Complete - Consensus-level validation
            if (txRequest.TransactionType == TransactionType.VBTC_V2_WITHDRAWAL_COMPLETE)
            {
                var txData = txRequest.Data;
                if (txData != null)
                {
                    try
                    {
                        var jobj = ConsensusData.ParseObjectNoDates(txData, dataReaderHeight);
                        var scUID = jobj["ContractUID"]?.ToObject<string>();
                        var withdrawalRequestHash = jobj["WithdrawalRequestHash"]?.ToObject<string>();
                        var btcTxHash = jobj["BTCTransactionHash"]?.ToObject<string>();

                        if (string.IsNullOrEmpty(scUID) || string.IsNullOrEmpty(withdrawalRequestHash) || 
                            string.IsNullOrEmpty(btcTxHash))
                            return (txResult, "Missing required fields for withdrawal complete (ContractUID, WithdrawalRequestHash, BTCTransactionHash).");

                        // Validate contract exists via state trei (available on ALL nodes)
                        var scStateTrei = SmartContractStateTrei.GetSmartContractState(scUID);
                        if (scStateTrei == null)
                            return (txResult, $"vBTC V2 contract not found in state trei: {scUID}");

                        // FIND-002 FIX: Look up the withdrawal request by transaction hash.
                        // NOTE: VBTCWithdrawalRequest is a LOCAL DB record — only the wallet node that created
                        // the withdrawal request has it. Remote nodes validating this TX via mempool won't have it.
                        // When not found, fall back to lightweight validation (contract + BTC hash already checked).
                        // Contract-scoped: a multi-contract request mints one row per contract
                        // under this hash, and this COMPLETE finalizes its own contract's row.
                        var withdrawalRequest = VBTCWithdrawalRequest.GetByTransactionHash(withdrawalRequestHash, scUID);

                        // From Globals.PathAuditRulesHeight a completion names a request that exists on its own contract.
                        // Every node writes the request table from the mined requests, in order, so a healthy node holds
                        // every row: no row means the completion names a request that does not exist on this contract, or
                        // this node's table is damaged. Either way this node cannot judge it as the network does, and it
                        // refuses rather than guess (a guess accepted what nodes holding the row refused).
                        var completeHeight = blockHeight ?? ((Globals.LastBlock?.Height ?? 0) + 1);
                        if (withdrawalRequest == null && completeHeight >= Globals.PathAuditRulesHeight)
                        {
                            if (blockVerify || blockDownloads)
                                ReportWithdrawalStoreGap(withdrawalRequestHash, scUID, txRequest);
                            return (txResult, NoWithdrawalRequestReason(withdrawalRequestHash, scUID));
                        }

                        if (withdrawalRequest != null)
                        {
                            // Full validation path (local node has the request record)
                            // FIND-002 + FIND-028 FIX: Allow the original requester OR an active vBTC validator
                            if (withdrawalRequest.RequestorAddress != txRequest.FromAddress)
                            {
                                // From the path-audit rules only the requester completes: apply (StateData.CompleteVBTCV2Withdrawal)
                                // and the store rebuild (ReplayComplete) have only ever honoured the requester's completion, so a
                                // validator's was mined and then changed nothing.
                                if (completeHeight >= Globals.PathAuditRulesHeight)
                                    return (txResult, $"Only the original requester ({withdrawalRequest.RequestorAddress}) can complete this withdrawal. Received from: {txRequest.FromAddress}");

                                var completingValidator = Bitcoin.Services.VBTCValidatorRegistry.GetValidatorAt(txRequest.FromAddress, Bitcoin.Services.VBTCValidatorRegistry.SetHeightFor(blockHeight));
                                if (completingValidator == null || !completingValidator.IsActive)
                                    return (txResult, $"Only the original requester ({withdrawalRequest.RequestorAddress}) or an active vBTC validator can complete this withdrawal. Received from: {txRequest.FromAddress}");
                            }

                            if (withdrawalRequest.IsCompleted)
                                return (txResult, $"Withdrawal request already completed: {withdrawalRequestHash}");
                        }
                        else
                        {
                            // Lightweight validation path (remote node — no local withdrawal request record).
                            // Contract existence already validated above. Just log and allow through.
                            LogUtility.Log($"[VBTC V2] Withdrawal request not in local DB for hash: {withdrawalRequestHash}. " +
                                $"Allowing TX through with lightweight validation (contract exists in State Trei).",
                                "TransactionValidatorService.VerifyTX()");
                        }

                        // Validate Bitcoin transaction hash format (64 hex chars)
                        if (btcTxHash.Length != 64 || !System.Text.RegularExpressions.Regex.IsMatch(btcTxHash, "^[0-9a-fA-F]{64}$"))
                            return (txResult, $"Invalid Bitcoin transaction hash format: {btcTxHash}");

                        // Fund-loss audit item 8 (re-audit): validator-local checks at ADMISSION only (third review: block
                        // acceptance must not depend on this node's local rows, or a fresh / mid-rebuild node refuses blocks
                        // its peers accept). One Bitcoin transaction pays one withdrawal; a bridge exit's transaction pays
                        // none; and when this node signed the withdrawal (its durable signing record - fourth review: every
                        // signer, not only the node that ran the ceremony), the COMPLETE must name the transaction it signed.
                        if (!blockVerify && !blockDownloads)
                        {
                            var refusal = Bitcoin.Services.CompletedWithdrawalConfirmation.AdmissionRefusal(scUID, withdrawalRequestHash, btcTxHash, withdrawalRequest?.LastSignedBtcTxId);
                            if (refusal != null)
                                return (txResult, refusal);
                        }
                    }
                    catch (Exception ex)
                    {
                        ErrorLogUtility.LogError($"Failed to validate VBTC_V2_WITHDRAWAL_COMPLETE transaction: {ex}", 
                            "TransactionValidatorService.VerifyTX()");
                        return (txResult, "Failed to validate vBTC V2 withdrawal complete transaction.");
                    }
                }
                else
                {
                    return (txResult, "Transaction data cannot be null for vBTC V2 withdrawal complete.");
                }
            }

            // FIND-018 Fix: VBTC V2 Withdrawal Cancel - Consensus-level validation
            // VbtcCancellationVoteRulesHeight: cancel and vote transactions follow VBTCCancellationVoting (one rule set
            // for validation, apply and the store rebuild). Below it the legacy checks that follow apply unchanged.
            var cancelVoteHeight = blockHeight ?? ((Globals.LastBlock?.Height ?? 0) + 1);
            var cancelVoteRulesActive = Bitcoin.Services.VBTCCancellationVoting.RulesActive(cancelVoteHeight);
            if (cancelVoteRulesActive && !watchedCancel && (txRequest.TransactionType == TransactionType.VBTC_V2_WITHDRAWAL_CANCEL
                                          || txRequest.TransactionType == TransactionType.VBTC_V2_WITHDRAWAL_VOTE))
            {
                try
                {
                    var rulesError = txRequest.TransactionType == TransactionType.VBTC_V2_WITHDRAWAL_CANCEL
                        ? Bitcoin.Services.VBTCCancellationVoting.ValidateCancel(txRequest, cancelVoteHeight)
                        : Bitcoin.Services.VBTCCancellationVoting.ValidateVote(txRequest, cancelVoteHeight);
                    if (rulesError != null)
                        return (txResult, rulesError);

                    // From the path-audit height a vote's withdrawal row must be here: an approving vote cancels it and
                    // refunds its escrow, which a node lacking the row (a damaged table) would not do. As for a
                    // completion, such a node refuses rather than guess.
                    if (txRequest.TransactionType == TransactionType.VBTC_V2_WITHDRAWAL_VOTE
                        && VoteWithdrawalRowMissing(txRequest, cancelVoteHeight, blockVerify || blockDownloads) is { } missingRow)
                        return (txResult, missingRow);
                }
                catch (Exception ex)
                {
                    ErrorLogUtility.LogError($"Failed to validate {txRequest.TransactionType} transaction: {ex}", "TransactionValidatorService.VerifyTX()");
                    return (txResult, $"Failed to validate vBTC V2 withdrawal {(txRequest.TransactionType == TransactionType.VBTC_V2_WITHDRAWAL_CANCEL ? "cancel" : "vote")} transaction.");
                }
            }

            if (!cancelVoteRulesActive && !watchedCancel && txRequest.TransactionType == TransactionType.VBTC_V2_WITHDRAWAL_CANCEL)
            {
                if (!string.IsNullOrWhiteSpace(txRequest.Data))
                {
                    try
                    {
                        var jobj = ConsensusData.ParseObjectNoDates(txRequest.Data, dataReaderHeight);
                        var scUID = jobj["ContractUID"]?.ToObject<string?>();
                        var withdrawalRequestHash = jobj["WithdrawalRequestHash"]?.ToObject<string?>();

                        if (string.IsNullOrEmpty(scUID))
                            return (txResult, "ContractUID is required for vBTC V2 withdrawal cancel.");
                        if (string.IsNullOrEmpty(withdrawalRequestHash))
                            return (txResult, "WithdrawalRequestHash is required for vBTC V2 withdrawal cancel.");

                        // Validate the withdrawal request exists and belongs to the sender
                        var withdrawalRequest = VBTCWithdrawalRequest.GetByTransactionHash(withdrawalRequestHash);
                        if (withdrawalRequest == null)
                            return (txResult, $"Withdrawal request not found: {withdrawalRequestHash}");
                        if (withdrawalRequest.RequestorAddress != txRequest.FromAddress)
                            return (txResult, "Only the original withdrawal requestor can submit a cancellation.");
                        if (withdrawalRequest.IsCompleted)
                            return (txResult, "Cannot cancel an already completed/cancelled withdrawal.");

                        // Check for duplicate cancellation
                        var existingCancel = VBTCWithdrawalCancellation.GetCancellationByWithdrawalHash(withdrawalRequestHash);
                        if (existingCancel != null)
                            return (txResult, "A cancellation request already exists for this withdrawal.");
                    }
                    catch (Exception ex)
                    {
                        ErrorLogUtility.LogError($"Failed to validate VBTC_V2_WITHDRAWAL_CANCEL transaction: {ex}",
                            "TransactionValidatorService.VerifyTX()");
                        return (txResult, "Failed to validate vBTC V2 withdrawal cancel transaction.");
                    }
                }
                else
                {
                    return (txResult, "Transaction data cannot be null for vBTC V2 withdrawal cancel.");
                }
            }

            // FIND-018 Fix: VBTC V2 Withdrawal Vote - Consensus-level validation
            if (!cancelVoteRulesActive && txRequest.TransactionType == TransactionType.VBTC_V2_WITHDRAWAL_VOTE)
            {
                if (!string.IsNullOrWhiteSpace(txRequest.Data))
                {
                    try
                    {
                        var jobj = ConsensusData.ParseObjectNoDates(txRequest.Data, dataReaderHeight);
                        var cancellationUID = jobj["CancellationUID"]?.ToObject<string?>();

                        if (string.IsNullOrEmpty(cancellationUID))
                            return (txResult, "CancellationUID is required for vBTC V2 withdrawal vote.");

                        // Validate the cancellation exists and is not processed
                        var cancellation = VBTCWithdrawalCancellation.GetCancellation(cancellationUID);
                        if (cancellation == null)
                            return (txResult, $"Cancellation request not found: {cancellationUID}");
                        if (cancellation.IsProcessed)
                            return (txResult, "Cannot vote on an already processed cancellation.");

                        // S3C §7.4: voter must be active AND in the contract's DKG snapshot (or the
                        // public set for legacy no-snapshot contracts) — same resolution as StateData.
                        var voterSetHeight = Bitcoin.Services.VBTCValidatorRegistry.SetHeightFor(blockHeight);
                        var voterSet = Bitcoin.Services.VBTCService.ResolveCancellationVoterSet(cancellation.SmartContractUID, voterSetHeight);
                        var validator = Bitcoin.Services.VBTCValidatorRegistry.GetValidatorAt(txRequest.FromAddress, voterSetHeight);
                        if (validator == null || !validator.IsActive || !voterSet.Contains(txRequest.FromAddress))
                            return (txResult, "Only validators in this contract's DKG snapshot can vote on its cancellation.");

                        // Prevent duplicate votes
                        if (VBTCWithdrawalCancellation.HasValidatorVoted(cancellationUID, txRequest.FromAddress))
                            return (txResult, "Validator has already voted on this cancellation.");
                    }
                    catch (Exception ex)
                    {
                        ErrorLogUtility.LogError($"Failed to validate VBTC_V2_WITHDRAWAL_VOTE transaction: {ex}",
                            "TransactionValidatorService.VerifyTX()");
                        return (txResult, "Failed to validate vBTC V2 withdrawal vote transaction.");
                    }
                }
                else
                {
                    return (txResult, "Transaction data cannot be null for vBTC V2 withdrawal vote.");
                }
            }

            // vBTC V2 Base bridge lock — same balance rules as transparent transfer; LockId must be unique on-chain.
            if (txRequest.TransactionType == TransactionType.VBTC_V2_BRIDGE_LOCK)
            {
                if (string.IsNullOrWhiteSpace(txRequest.Data))
                    return (txResult, "Transaction data cannot be null for vBTC V2 bridge lock.");

                // Mempool policy, never a block rule (every block path passes its height): a sender has at most
                // MaxPendingBridgeLocksPerSender locks waiting. Admission refuses one more, and a producer drops a pooled
                // one that has that many of its sender's ahead of it, so a backlog kept from before a restart goes too.
                if (!blockVerify && !blockDownloads && blockHeight == null
                    && TransactionData.BridgeLocksAhead(txRequest) >= MaxPendingBridgeLocksPerSender)
                    return (txResult, $"This address already has {MaxPendingBridgeLocksPerSender} bridge locks waiting to be mined. Send more once they are in a block.");

                try
                {
                    var jobj = ConsensusData.ParseObjectNoDates(txRequest.Data, dataReaderHeight);
                    var fn = jobj["Function"]?.ToObject<string>();
                    if (fn != "VBTCBridgeLock()")
                        return (txResult, "Invalid Function for vBTC V2 bridge lock.");

                    var scUID = jobj["ContractUID"]?.ToObject<string>();
                    var lockId = jobj["LockId"]?.ToObject<string>();
                    var amount = jobj["Amount"]?.ToObject<decimal?>();
                    var amountSats = jobj["AmountSats"]?.ToObject<long?>();
                    var evmDestination = jobj["EvmDestination"]?.ToObject<string>();

                    if (string.IsNullOrEmpty(scUID) || string.IsNullOrEmpty(lockId))
                        return (txResult, "ContractUID and LockId are required for bridge lock.");
                    // The lock is stored under its id trimmed: one of spaces only was debited and stored where no look-up
                    // finds it, and one with spaces around it is not the id it is found by (fifth review, round 17).
                    if ((blockHeight ?? (Globals.LastBlock?.Height ?? 0) + 1) >= Globals.PathAuditRulesHeight
                        && (string.IsNullOrWhiteSpace(lockId) || lockId != lockId.Trim()))
                        return (txResult, "A bridge LockId is not blank and has no spaces around it.");
                    // ... and at most 64 characters: every plan names its locks in one transaction under the size cap, and
                    // long ids filled it so every burn reaching them was refused (fifth review, round 27).
                    // ... of letters, digits, '-' and '_': a quote or backslash takes four bytes where a plan's size is
                    // measured, and long ids of them pushed plans over the cap (round 29).
                    if ((blockHeight ?? (Globals.LastBlock?.Height ?? 0) + 1) >= Globals.PathAuditRulesHeight
                        && !lockId.All(c => (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '-' || c == '_'))
                        return (txResult, "A bridge LockId is made of letters, digits, '-' and '_'.");
                    if ((blockHeight ?? (Globals.LastBlock?.Height ?? 0) + 1) >= Globals.PathAuditRulesHeight
                        && lockId.Length > VerifiedXCore.Bitcoin.Services.BridgePoolUnlockService.MaxLockIdLength)
                        return (txResult, $"A bridge LockId is at most {VerifiedXCore.Bitcoin.Services.BridgePoolUnlockService.MaxLockIdLength} characters.");

                    // Reserve-held vBTC is locked: bridge locks from a reserve address are denied.
                    if (txRequest.FromAddress.StartsWith("xRBX"))
                        return (txResult, "Reserve accounts cannot bridge vBTC. Move the vBTC to a normal VFX address first.");

                    // The vault's state, read once for every check below: the document holds the vault's whole ledger.
                    var lockScState = SmartContractStateTrei.GetSmartContractState(scUID);

                    // VX-01: the tokenization ledger may only be operated on a vBTC V2 contract. Asked first: this answer is
                    // kept, and another contract's code is not run to be told whether it is an S3C one.
                    if (lockScState == null)
                        return (txResult, $"vBTC V2 contract not found in state trei: {scUID}");
                    if (!Bitcoin.Services.VBTCService.IsVbtcV2Contract(lockScState))
                        return (txResult, $"Contract {scUID} is not a vBTC V2 contract.");

                    // S3C §6.3: consensus-enforced bridge block — reject bridge-lock for an S3C
                    // contract (IsS3C read from state trei) so a malicious owner can't bypass the
                    // client gate and recreate the third-party stuck-funds danger (§6.2).
                    if (Bitcoin.Services.VBTCService.ResolveContractIsS3C(scUID, lockScState))
                        return (txResult, "vBTC.b bridge is not available for S3C contracts.");

                    // A watched vault whose key cannot sign any more pays nobody: its vBTC does not go into the pool
                    // that bridge exits are paid from (plan 8.8).
                    if (Bitcoin.Attestation.BtcVaultKeys.CannotSignRefusal(lockScState?.SmartContractUID ?? scUID, blockHeight ?? Bitcoin.Services.VBTCService.NextBlockHeight) is { } cannotSign)
                        return (txResult, cannotSign);
                    // From BridgeVaultKeyFloorHeight (in admission, the block it would enter) a vault backs vBTC.b only while its
                    // key signs with the re-key count and is not due for replacement.
                    if (Bitcoin.Attestation.BtcVaultKeys.BridgeLockKeyRefusal(lockScState?.SmartContractUID ?? scUID, blockHeight ?? Bitcoin.Services.VBTCService.NextBlockHeight) is { } weakKey)
                        return (txResult, weakKey);

                    if (txRequest.FromAddress != txRequest.ToAddress)
                        return (txResult, "Bridge lock must be a self-transaction (from == to).");

                    // VX-01: shared vBTC amount rule (positive, at most 8 decimal places). A sub-satoshi
                    // Amount used to pass because AmountSats is the truncated value.
                    var lockAmountError = Bitcoin.Services.VBTCService.GetVbtcAmountError(amount, "bridge lock");
                    if (lockAmountError != null)
                        return (txResult, lockAmountError);

                    if (!amountSats.HasValue)
                        return (txResult, "AmountSats is required for bridge lock.");

                    var expectedSats = (long)(amount.Value * 100_000_000M);
                    if (expectedSats != amountSats.Value)
                        return (txResult, "AmountSats does not match Amount for bridge lock.");

                    // A lock is at least the smallest withdrawal. Refused at admission at every height; in blocks from
                    // BridgeLockMinimumHeight.
                    if ((blockHeight == null || blockHeight.Value >= Globals.BridgeLockMinimumHeight)
                        && amountSats.Value < Bitcoin.Services.VBTCService.MinBridgeLockSats)
                        return (txResult, $"A bridge lock is at least {Bitcoin.Services.VBTCService.MinBridgeLockSats} sats ({Bitcoin.Services.VBTCService.MinBridgeLockSats / 100_000_000M:0.########} vBTC), the smallest withdrawal.");
                    // ... and from BridgeLockPartMinimumHeight (in admission, the block it would enter) at least the smallest
                    // part a vault pays in an exit to Bitcoin, so a fresh lock can pay one by itself.
                    if ((blockHeight ?? Bitcoin.Services.VBTCService.NextBlockHeight) >= Globals.BridgeLockPartMinimumHeight
                        && amountSats.Value < Bitcoin.Services.VBTCService.MinBridgeLockPartSats)
                        return (txResult, $"A bridge lock is at least {Bitcoin.Services.VBTCService.MinBridgeLockPartSats} sats ({Bitcoin.Services.VBTCService.MinBridgeLockPartSats / 100_000_000M:0.########} vBTC), the smallest part of an exit to Bitcoin.");

                    if (string.IsNullOrEmpty(evmDestination) || !evmDestination.StartsWith("0x") || evmDestination.Length != 42)
                        return (txResult, "Invalid EvmDestination for bridge lock.");

                    // ... and an address Base can mint to: "0x" and 40 hex digits, not the zero address. A shorter one padded
                    // with spaces to 42, or the zero address, debited vBTC that no mint could ever pay. Refused at admission at
                    // every height; in blocks from BridgeLockEvmAddressHeight.
                    if ((blockHeight == null || blockHeight.Value >= Globals.BridgeLockEvmAddressHeight)
                        && !VerifiedXCore.Bitcoin.Services.BridgeTxRules.IsMintableEvmAddress(evmDestination))
                        return (txResult, BridgeLockDestinationNotMintableReason);

                    // Validators never sign a Base mint for a destination that begins with an admin message tag, so a lock to
                    // one would debit vBTC that is never minted. Refused at admission at every height; in blocks from the
                    // path-audit height.
                    if ((blockHeight == null || blockHeight.Value >= Globals.PathAuditRulesHeight)
                        && VerifiedXCore.Bitcoin.Services.BaseBridgeAttestationService.DestinationStartsWithAdminTag(evmDestination))
                        return (txResult, BridgeLockDestinationIsAdminTagReason);

                    if (VBTCBridgeLockState.GetByLockId(lockId) != null)
                        return (txResult, "Bridge LockId already exists on-chain.");

                    var spendCheck = await ValidateVbtcTransparentSpendForBridgeLock(lockScState, txRequest.FromAddress, amount.Value, blockVerify, blockDownloads, blockHeight ?? Bitcoin.Services.VBTCService.NextBlockHeight);
                    if (!spendCheck.Ok)
                        return (txResult, spendCheck.Message);

                    // From SeatRolesHeight (in admission, the block it would enter) a lock that would take the Bitcoin locked
                    // for vBTC.b past one bitcoin a seat is refused. A block's locks are counted together by BridgeIntraBlockGuard.
                    // After the sender's balance: what is locked is summed over the open locks, and a sender without the vBTC
                    // is refused first. Both refuse, so only the order of refusals changes.
                    if (Bitcoin.Services.BridgeLockCeiling.Refusal(amountSats.Value, blockHeight ?? Bitcoin.Services.VBTCService.NextBlockHeight) is { } overCeiling)
                        return (txResult, overCeiling);
                }
                catch (Exception ex)
                {
                    ErrorLogUtility.LogError($"Failed to validate VBTC_V2_BRIDGE_LOCK transaction: {ex}",
                        "TransactionValidatorService.VerifyTX()");
                    return (txResult, "Failed to validate vBTC V2 bridge lock transaction.");
                }
            }

            if (txRequest.TransactionType == TransactionType.VBTC_V2_BRIDGE_UNLOCK)
            {
                if (string.IsNullOrWhiteSpace(txRequest.Data))
                    return (txResult, "Transaction data cannot be null for vBTC V2 bridge unlock.");
                // The single-lock unlock is built by nothing, and its burn names no destination the seats could attest: from
                // the seats' roles height an exit to VFX is a pool unlock (TM-X2).
                if (VerifiedXCore.Bitcoin.Services.BurnAttestations.Active(blockHeight ?? ((Globals.LastBlock?.Height ?? 0) + 1)))
                    return (txResult, "From the seats' roles height a burn is redeemed on VFX by a pool unlock, which the seats attest.");

                try
                {
                    var jobj = ConsensusData.ParseObjectNoDates(txRequest.Data, dataReaderHeight);
                    var fn = jobj["Function"]?.ToObject<string>();
                    if (fn != "VBTCBridgeUnlock()")
                        return (txResult, "Invalid Function for vBTC V2 bridge unlock.");

                    var scUID = jobj["ContractUID"]?.ToObject<string>();
                    var lockId = jobj["LockId"]?.ToObject<string>();
                    var amount = jobj["Amount"]?.ToObject<decimal?>();
                    var amountSats = jobj["AmountSats"]?.ToObject<long?>();
                    var exitBurnTxHash = jobj["ExitBurnTxHash"]?.ToObject<string>();

                    if (string.IsNullOrEmpty(scUID) || string.IsNullOrEmpty(lockId))
                        return (txResult, "ContractUID and LockId are required for bridge unlock.");

                    if (txRequest.FromAddress != txRequest.ToAddress)
                        return (txResult, "Bridge unlock must be a self-transaction (from == to).");

                    if (!amount.HasValue || amount.Value <= 0 || !amountSats.HasValue)
                        return (txResult, "Amount and AmountSats are required for bridge unlock.");

                    var expectedSats = (long)(amount.Value * 100_000_000M);
                    if (expectedSats != amountSats.Value)
                        return (txResult, "AmountSats does not match Amount for bridge unlock.");

                    if (!IsValidBurnId(exitBurnTxHash, blockHeight ?? (Globals.LastBlock.Height + 1)))
                        return (txResult, "ExitBurnTxHash must be a 32-byte hex string (optionally 0x-prefixed).");

                    var unlockGateHeight = blockHeight ?? (Globals.LastBlock.Height + 1);
                    // From the path-audit height a lock is named by its own id exactly, as an exit names it: the lookup trims
                    // and ignores case, and the block's guard compares ids as written, so an unlock under an alias ("L1 ")
                    // and an exit under the real id drew the same lock in one block.
                    if (unlockGateHeight >= Globals.PathAuditRulesHeight && VBTCBridgeLockState.GetByLockId(lockId) is { } named
                        && !string.Equals(lockId, named.LockId, StringComparison.Ordinal))
                        return (txResult, $"Bridge unlock must name the lock by its own id ({named.LockId}).");
                    // The lock the unlock names, before its votes: these read one record, and an unlock that fails any of
                    // them is refused whatever its votes say, so no signature is checked for it.
                    var rec = VBTCBridgeLockState.GetByLockId(lockId);
                    if (rec == null)
                        return (txResult, "Unknown bridge LockId (no prior lock on-chain).");

                    if (rec.IsUnlocked)
                        return (txResult, "Bridge lock already unlocked.");

                    if (rec.OwnerAddress != txRequest.FromAddress)
                        return (txResult, "Bridge unlock signer must match original lock owner.");

                    if (rec.SmartContractUID != scUID)
                        return (txResult, "ContractUID does not match the locked bridge record.");

                    if (rec.AmountSats != amountSats.Value)
                        return (txResult, "AmountSats does not match the locked bridge record.");

                    var unlockStrict = unlockGateHeight >= Globals.BridgeBurnBindingHeight;
                    if (unlockStrict)
                    {
                        // Hardened: votes must come from the caster committee for this height; the
                        // Base tx must be a successful call INTO the bridge contract; burn is single-use.
                        var votesTok = jobj["CasterConsensusVotes"];
                        if (votesTok == null || votesTok.Type != JTokenType.Array)
                            return (txResult, "Bridge unlock requires CasterConsensusVotes array.");
                        var votes = votesTok.ToObject<List<CasterConsensusVote>>();
                        var (votesOk, votesReason) = BridgeCasterConsensus.TryVerifyVotesFromCommittee(votes, exitBurnTxHash!.Trim(), "EXIT", unlockGateHeight,
                            eachCasterOnce: (blockHeight == null && !blockVerify && !blockDownloads) || unlockGateHeight >= Globals.BridgeVoteOncePerCasterHeight);
                        if (!votesOk)
                            return (txResult, $"{BridgeCasterConsensus.VotesRejectedPrefix}VBTCb unlock: {votesReason}");
                        if (VBTCBridgeConsumedBurn.IsBurnUsedAnywhere(exitBurnTxHash))
                            return (txResult, "Exit burn transaction has already been consumed.");
                        // Admission-time only: block validation relies on the committee-bound votes above
                        // (deterministic); a live RPC answer must never decide block validity.
                        if (BridgeBurnEvidencePolicy.ShouldQueryBase(blockHeight, BaseBridgeService.IsBridgeConfigured))
                        {
                            var (rcptOk, rcptReason) = await ProposalReceipts.Contract(proposalReceipts, exitBurnTxHash.Trim());
                            if (!rcptOk)
                                return (txResult, $"Exit burn transaction could not be verified on Base: {rcptReason}");
                        }
                    }
                    else if (BaseBridgeService.IsBridgeConfigured)
                    {
                        var votesTok = jobj["CasterConsensusVotes"];
                        if (votesTok == null || votesTok.Type != JTokenType.Array)
                            return (txResult, "Bridge unlock requires CasterConsensusVotes array.");

                        var votes = votesTok.ToObject<List<CasterConsensusVote>>();
                        if (votes == null || !BridgeCasterConsensus.TryVerifyVotes(votes, exitBurnTxHash!.Trim(), "EXIT"))
                            return (txResult, "Caster consensus votes invalid or insufficient for VBTCb unlock.");

                        var burnOk = await ProposalReceipts.Legacy(proposalReceipts, exitBurnTxHash.Trim());
                        if (burnOk == null) return (txResult, BaseBridgeService.NotYetOnBase);
                        if (!burnOk.Value)
                            return (txResult, "Exit burn transaction could not be verified on Base.");
                    }
                }
                catch (Exception ex)
                {
                    ErrorLogUtility.LogError($"Failed to validate VBTC_V2_BRIDGE_UNLOCK transaction: {ex}",
                        "TransactionValidatorService.VerifyTX()");
                    return (txResult, "Failed to validate vBTC V2 bridge unlock transaction.");
                }
            }

            if (txRequest.TransactionType == TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK)
            {
                if (string.IsNullOrWhiteSpace(txRequest.Data))
                    return (txResult, "Transaction data cannot be null for vBTC V2 bridge pool unlock.");

                try
                {
                    var jobj = ConsensusData.ParseObjectNoDates(txRequest.Data, dataReaderHeight);
                    var fn = jobj["Function"]?.ToObject<string>();
                    if (fn != "VBTCBridgePoolUnlock()")
                        return (txResult, "Invalid Function for vBTC V2 bridge pool unlock.");

                    var totalAmount = jobj["TotalAmount"]?.ToObject<decimal?>();
                    var totalAmountSats = jobj["TotalAmountSats"]?.ToObject<long?>();
                    var vfxDestAddr = jobj["VfxDestinationAddress"]?.ToObject<string>();
                    var exitBurnTxHash = jobj["ExitBurnTxHash"]?.ToObject<string>();
                    var allocations = jobj["Allocations"];

                    if (!totalAmount.HasValue || totalAmount.Value <= 0 || !totalAmountSats.HasValue)
                        return (txResult, "TotalAmount and TotalAmountSats are required for bridge pool unlock.");

                    var expectedSats = (long)(totalAmount.Value * 100_000_000M);
                    if (expectedSats != totalAmountSats.Value)
                        return (txResult, "TotalAmountSats does not match TotalAmount for bridge pool unlock.");

                    if (string.IsNullOrEmpty(vfxDestAddr))
                        return (txResult, "VfxDestinationAddress is required for bridge pool unlock.");

                    if (!IsValidBurnId(exitBurnTxHash, blockHeight ?? (Globals.LastBlock.Height + 1)))
                        return (txResult, "ExitBurnTxHash must be a 32-byte hex string (optionally 0x-prefixed).");

                    if (txRequest.FromAddress != txRequest.ToAddress)
                        return (txResult, "Bridge pool unlock must be a self-transaction (from == to).");

                    if (allocations == null || allocations.Type != JTokenType.Array || !allocations.HasValues)
                        return (txResult, "Allocations array is required for bridge pool unlock.");

                    // Height-gated hardening (BridgeBurnBindingHeight): votes must come from the caster
                    // committee for this height and bind amount + destination; the Base burn must be a
                    // real VfxExitBurned event on the bridge contract matching them; the burn hash is
                    // single-use; allocations must be valid against current lock state.
                    var poolGateHeight = blockHeight ?? (Globals.LastBlock.Height + 1);
                    var poolStrict = poolGateHeight >= Globals.BridgeBurnBindingHeight;
                    var poolBurnHash = exitBurnTxHash!.Trim();

                    // Shape tightening (gated by BridgeIntraBlockGuardHeight): committee submitter, canonical valid
                    // destination, exact sats/decimal pair. Before the credit and attestation checks below, which read the
                    // name table and the burn's attestations: every check here refuses, so only the order of refusals changes.
                    if (poolStrict && poolGateHeight >= Globals.BridgeIntraBlockGuardHeight)
                    {
                        var (shapeOk, shapeReason) = BridgeTxRules.CheckPoolUnlockShape(txRequest.FromAddress, vfxDestAddr, totalAmount.Value, totalAmountSats.Value,
                            BridgeCasterConsensus.CountingCommitteeForHeight(poolGateHeight));
                        if (!shapeOk) return (txResult, shapeReason);
                    }

                    // It credits an address: a registered name burned on Base is resolved once, when the unlock is built
                    // (from Globals.PoolUnlockCreditsAddressHeight).
                    if (BridgeTxRules.PoolUnlockCreditRefusal(jobj, poolGateHeight) is { } creditRefusal)
                        return (txResult, creditRefusal);

                    // From the seats' roles height the burn must be attested by two thirds of P first (TM-X2), whatever
                    // the committee voted.
                    if (VerifiedXCore.Bitcoin.Services.BurnAttestations.ExitRefusal(VerifiedXCore.Bitcoin.Services.BurnAttestations.PoolExit,
                            poolBurnHash, totalAmountSats.Value, vfxDestAddr, null, null, poolGateHeight) is { } poolNotAttested)
                        return (txResult, poolNotAttested);

                    if (poolStrict)
                    {
                        var votesTok = jobj["CasterConsensusVotes"];
                        if (votesTok == null || votesTok.Type != JTokenType.Array)
                            return (txResult, "Bridge pool unlock requires CasterConsensusVotes array.");
                        var votes = votesTok.ToObject<List<CasterConsensusVote>>();
                        // From Globals.BridgeVotesBoundToAttemptHeight the votes count for the caster they elected, and only
                        // while they are recent.
                        var (poolAttempt, poolAttemptRefusal) = BridgeCasterConsensus.AttemptFor(txRequest.FromAddress, null, poolGateHeight, blockHeight, blockTime);
                        if (poolAttemptRefusal != null)
                            return (txResult, poolAttemptRefusal);
                        var (votesOk, votesReason) = BridgeCasterConsensus.VerifyBoundVotes(votes, poolBurnHash, "POOL_EXIT", totalAmountSats.Value, vfxDestAddr, poolGateHeight,
                            eachCasterOnce: (blockHeight == null && !blockVerify && !blockDownloads) || poolGateHeight >= Globals.BridgeVoteOncePerCasterHeight,
                            attempt: poolAttempt);
                        if (!votesOk)
                            return (txResult, $"{BridgeCasterConsensus.VotesRejectedPrefix}pool unlock: {votesReason}");

                        if (VBTCBridgeConsumedBurn.IsBurnUsedAnywhere(poolBurnHash))
                            return (txResult, "Exit burn transaction has already been consumed.");

                        var (allocOk, allocReason) = ValidateBridgeAllocations(allocations, totalAmount.Value, poolGateHeight);
                        if (!allocOk)
                            return (txResult, $"Bridge pool unlock allocations invalid: {allocReason}");

                        // Admission-time only: block validation relies on the committee-bound votes above
                        // (deterministic); a live RPC answer must never decide block validity.
                        if (BridgeBurnEvidencePolicy.ShouldQueryBase(blockHeight, BaseBridgeService.IsBridgeConfigured))
                        {
                            var (evOk, ev, evReason) = await BaseBridgeService.TryGetBurnEventAsync(poolBurnHash, vfxExit: true, proposalReceipts);
                            if (!evOk || ev == null)
                                return (txResult, $"Exit burn transaction could not be verified on Base: {evReason}");
                            if (ev.AmountSats != totalAmountSats.Value)
                                return (txResult, "Exit burn amount does not match TotalAmountSats.");
                            if (!string.Equals(ev.Destination, vfxDestAddr.Trim(), StringComparison.Ordinal))
                                return (txResult, "Exit burn destination does not match VfxDestinationAddress.");
                        }
                    }
                    else if (BaseBridgeService.IsBridgeConfigured)
                    {
                        var votesTok = jobj["CasterConsensusVotes"];
                        if (votesTok == null || votesTok.Type != JTokenType.Array)
                            return (txResult, "Bridge pool unlock requires CasterConsensusVotes array.");

                        var votes = votesTok.ToObject<List<CasterConsensusVote>>();
                        if (votes == null || !BridgeCasterConsensus.TryVerifyVotes(votes, poolBurnHash, "POOL_EXIT"))
                            return (txResult, "Caster consensus votes invalid or insufficient for pool unlock.");

                        var burnOk = await ProposalReceipts.Legacy(proposalReceipts, poolBurnHash);
                        if (burnOk == null) return (txResult, BaseBridgeService.NotYetOnBase);
                        if (!burnOk.Value)
                            return (txResult, "Exit burn transaction could not be verified on Base.");
                    }
                }
                catch (Exception ex)
                {
                    ErrorLogUtility.LogError($"Failed to validate VBTC_V2_BRIDGE_POOL_UNLOCK transaction: {ex}",
                        "TransactionValidatorService.VerifyTX()");
                    return (txResult, "Failed to validate vBTC V2 bridge pool unlock transaction.");
                }
            }

            if (txRequest.TransactionType == TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC)
            {
                if (string.IsNullOrWhiteSpace(txRequest.Data))
                    return (txResult, "Transaction data cannot be null for bridge exit to BTC.");

                // Bridge exit TXs are broadcast by casters on behalf of Base users and MUST be fee-free.
                // Any non-zero fee indicates a misconfigured builder (see the prior CompleteWithdrawal bug).
                if (txRequest.Fee != 0M)
                    return (txResult, "Bridge exit to BTC must be fee-free (Fee must equal 0).");
                if (txRequest.Amount != 0M)
                    return (txResult, "Bridge exit to BTC must carry zero VFX amount.");

                try
                {
                    var jobj = ConsensusData.ParseObjectNoDates(txRequest.Data, dataReaderHeight);
                    if (jobj["Function"]?.ToObject<string>() != "VBTCBridgeExitToBTC()")
                        return (txResult, "Invalid Function for bridge exit to BTC.");

                    var scUID = jobj["ContractUID"]?.ToObject<string>();
                    var lockId = jobj["LockId"]?.ToObject<string>();
                    var amount = jobj["Amount"]?.ToObject<decimal?>();
                    var amountSats = jobj["AmountSats"]?.ToObject<long?>();
                    var btcDestination = jobj["BtcDestination"]?.ToObject<string>();
                    var baseBurnTxHash = jobj["BaseBurnTxHash"]?.ToObject<string>();

                    if (string.IsNullOrEmpty(scUID) || string.IsNullOrEmpty(lockId) || !amount.HasValue || !amountSats.HasValue ||
                        string.IsNullOrEmpty(btcDestination) || string.IsNullOrEmpty(baseBurnTxHash))
                        return (txResult, "Missing required fields for bridge exit to BTC.");

                    if (txRequest.FromAddress != txRequest.ToAddress)
                        return (txResult, "Bridge exit to BTC must be a self-transaction (from == to).");

                    if (!IsValidBurnId(baseBurnTxHash, blockHeight ?? (Globals.LastBlock.Height + 1)))
                        return (txResult, "BaseBurnTxHash must be a valid 32-byte hex transaction hash.");

                    // Duplicate burn: post-gate use the normalized, cross-path check (consumed registry,
                    // non-FAILED exit records, finalized locks) so a case/0x variant of an already-used
                    // burn cannot draw the locks a second time; a FAILED exit may be re-exited.
                    var exitDupGateHeight = blockHeight ?? (Globals.LastBlock.Height + 1);
                    if (exitDupGateHeight >= Globals.BridgeIntraBlockGuardHeight)
                    {
                        if (VBTCBridgeConsumedBurn.IsBurnUsedAnywhere(baseBurnTxHash))
                            return (txResult, "Duplicate Base burn transaction for bridge exit to BTC.");
                    }
                    else if (VBTCBridgeBtcExitState.GetByBurnHash(baseBurnTxHash) != null)
                        return (txResult, "Duplicate Base burn transaction for bridge exit to BTC.");

                    var exitGateHeight = blockHeight ?? (Globals.LastBlock.Height + 1);
                    var exitStrict = exitGateHeight >= Globals.BridgeBurnBindingHeight;
                    var exitBurnHash = baseBurnTxHash.Trim();

                    // An exit that carries allocations is recorded, and its locks drawn, from TotalAmount and TotalAmountSats
                    // alone (StateData.ApplyVBTCBridgeExitToBTC), so it carries both: an exit that is accepted is one that is
                    // recorded. At admission at once; in a block from Globals.BridgeExitCarriesTotalsHeight.
                    if (jobj["Allocations"] != null
                        && ((blockHeight == null && !blockVerify && !blockDownloads) || exitGateHeight >= Globals.BridgeExitCarriesTotalsHeight)
                        && (jobj["TotalAmount"]?.ToObject<decimal?>() == null || jobj["TotalAmountSats"]?.ToObject<long?>() == null))
                        return (txResult, "A bridge exit to BTC that carries allocations carries TotalAmount and TotalAmountSats.");

                    // Its allocations are a JSON array of at least one: the typed reader also took an object holding the list
                    // under "$values", which the allocation check below and the block's lock guard did not read as allocations.
                    // At admission at once; in a block from Globals.BridgeAllocationsArrayHeight.
                    if (((blockHeight == null && !blockVerify && !blockDownloads) || exitGateHeight >= Globals.BridgeAllocationsArrayHeight)
                        && jobj["Allocations"] is not JArray { HasValues: true })
                        return (txResult, "A bridge exit to BTC carries its Allocations as a JSON array of at least one allocation.");

                    // From Globals.ExitMinPayoutHeight the holder's least payout it carries is a whole number of satoshis no
                    // larger than the exit (none carried: 0).
                    long exitMinPayout = 0;
                    if (exitGateHeight >= Globals.ExitMinPayoutHeight && jobj["MinPayoutSats"] is { } exitMinToken)
                    {
                        if (exitMinToken is not JValue { Type: JTokenType.Integer, Value: long exitMinValue })
                            return (txResult, "A bridge exit's MinPayoutSats is a whole number of satoshis.");
                        exitMinPayout = exitMinValue;
                        if (exitMinPayout < 0 || exitMinPayout > (jobj["TotalAmountSats"]?.ToObject<long?>() ?? amountSats.Value))
                            return (txResult, "A bridge exit's MinPayoutSats is at least 0 and at most its amount.");
                    }

                    // From Globals.ExitPartRefundHeight the Base address that burned, when carried, is written as a refund names it.
                    var exitBurner = "";
                    if ((exitGateHeight >= Globals.ExitPartRefundHeight || exitGateHeight >= Globals.ExitBurnerRequiredHeight || exitGateHeight >= Globals.BridgeBurnOutcomeHeight)
                        && jobj["BaseBurner"] is { } exitBurnerToken)
                    {
                        if (exitBurnerToken.Type != JTokenType.String || !BridgeBurnRefundRules.IsBurnerAddress(exitBurnerToken.ToObject<string>()))
                            return (txResult, "A bridge exit's BaseBurner is a Base address (\"0x\" and 40 lower-case hex digits).");
                        exitBurner = exitBurnerToken.ToObject<string>()!;
                    }
                    // From Globals.ExitBurnerRequiredHeight it is carried: a part refunded by rule (never payable, or unpaid after
                    // a void) is refunded to it, and an exit without it completed on its other parts with that share paid to
                    // nobody. A caster reads it from the burn on Base before it votes, so an exit can always name it.
                    if (exitGateHeight >= Globals.ExitBurnerRequiredHeight && string.IsNullOrEmpty(exitBurner))
                        return (txResult, "A bridge exit names the Base address that burned (BaseBurner).");

                    // From the seats' roles height the burn must be attested by two thirds of P first (TM-X2): its amount and
                    // destination, and the least payout and burner where the exit names them.
                    if (VerifiedXCore.Bitcoin.Services.BurnAttestations.ExitRefusal(VerifiedXCore.Bitcoin.Services.BurnAttestations.BtcExit,
                            exitBurnHash, jobj["TotalAmountSats"]?.ToObject<long?>() ?? amountSats.Value, btcDestination,
                            exitGateHeight >= Globals.ExitMinPayoutHeight && (jobj["MinPayoutSats"] != null || exitGateHeight >= Globals.BridgeBurnOutcomeHeight) ? exitMinPayout : null,
                            string.IsNullOrEmpty(exitBurner) ? null : exitBurner, exitGateHeight) is { } exitNotAttested)
                        return (txResult, exitNotAttested);

                    if (exitStrict)
                    {
                        // Submitter tightening (gated by BridgeIntraBlockGuardHeight): only the handler caster, checked with
                        // the sender's signature above, before the bridge's records are read.

                        // V3 payloads carry TotalAmount/TotalAmountSats + Allocations; legacy carries Amount/AmountSats.
                        var exitTotal = jobj["TotalAmount"]?.ToObject<decimal?>() ?? amount.Value;
                        var exitTotalSats = jobj["TotalAmountSats"]?.ToObject<long?>() ?? amountSats.Value;
                        if ((long)(exitTotal * 100_000_000M) != exitTotalSats)
                            return (txResult, "TotalAmountSats does not match TotalAmount for bridge exit to BTC.");

                        var votesTok = jobj["CasterConsensusVotes"];
                        if (votesTok == null || votesTok.Type != JTokenType.Array)
                            return (txResult, "VBTCb exit to BTC requires CasterConsensusVotes array.");
                        var votes = votesTok.ToObject<List<CasterConsensusVote>>();
                        // From Globals.BridgeVotesBoundToAttemptHeight the votes count for the caster they elected, only while
                        // they are recent, and, when the burn's earlier exit failed, only if they were given after it.
                        var (exitAttempt, exitAttemptRefusal) = BridgeCasterConsensus.AttemptFor(txRequest.FromAddress, exitBurnHash, exitGateHeight, blockHeight, blockTime);
                        if (exitAttemptRefusal != null)
                            return (txResult, exitAttemptRefusal);
                        // From Globals.ExitPartRefundHeight the votes are bound to the burner, from Globals.ExitMinPayoutHeight to the
                        // holder's least payout.
                        var (votesOk, votesReason) = BridgeCasterConsensus.VerifyBoundVotes(votes, exitBurnHash, "BTC_EXIT", exitTotalSats, btcDestination, exitGateHeight,
                            eachCasterOnce: (blockHeight == null && !blockVerify && !blockDownloads) || exitGateHeight >= Globals.BridgeVoteOncePerCasterHeight,
                            attempt: exitAttempt,
                            voteMessage: exitGateHeight >= Globals.ExitMinPayoutHeight || exitGateHeight >= Globals.ExitPartRefundHeight
                                ? v => BridgeCasterConsensus.BuildExitVoteMessage(v.BaseBurnTxHash, exitTotalSats, btcDestination, exitMinPayout, exitGateHeight, v.Timestamp, exitBurner)
                                : null);
                        if (!votesOk)
                            return (txResult, $"{BridgeCasterConsensus.VotesRejectedPrefix}exit to BTC: {votesReason}");

                        var exitAllocs = jobj["Allocations"];
                        if (exitAllocs != null && exitAllocs.Type == JTokenType.Array && exitAllocs.HasValues)
                        {
                            var (allocOk, allocReason) = ValidateBridgeAllocations(exitAllocs, exitTotal, exitGateHeight);
                            if (!allocOk)
                                return (txResult, $"Bridge exit to BTC allocations invalid: {allocReason}");
                        }

                        // Admission-time only: block validation relies on the committee-bound votes above
                        // (deterministic); a live RPC answer must never decide block validity.
                        if (BridgeBurnEvidencePolicy.ShouldQueryBase(blockHeight, BaseBridgeService.IsBridgeConfigured))
                        {
                            var (evOk, ev, evReason) = await BaseBridgeService.TryGetBurnEventAsync(exitBurnHash, vfxExit: false, proposalReceipts);
                            if (!evOk || ev == null)
                                return (txResult, $"Base burn transaction could not be verified: {evReason}");
                            if (ev.AmountSats != exitTotalSats)
                                return (txResult, "Base burn amount does not match the exit amount.");
                            if (!string.Equals(ev.Destination, btcDestination.Trim(), StringComparison.Ordinal))
                                return (txResult, "Base burn destination does not match BtcDestination.");
                            if (exitGateHeight >= Globals.ExitMinPayoutHeight && ev.MinPayoutSats != exitMinPayout)
                                return (txResult, "Base burn's minimum payout does not match the exit's MinPayoutSats.");
                            if (exitGateHeight >= Globals.ExitPartRefundHeight && !string.Equals((ev.Burner ?? "").Trim(), exitBurner, StringComparison.OrdinalIgnoreCase))
                                return (txResult, "Base burn's burner does not match the exit's BaseBurner.");
                        }
                    }
                    else if (BaseBridgeService.IsBridgeConfigured)
                    {
                        var votesTok = jobj["CasterConsensusVotes"];
                        if (votesTok == null || votesTok.Type != JTokenType.Array)
                            return (txResult, "VBTCb exit to BTC requires CasterConsensusVotes array.");
                        var votes = votesTok.ToObject<List<CasterConsensusVote>>();
                        if (votes == null || !BridgeCasterConsensus.TryVerifyVotes(votes, exitBurnHash, "BTC_EXIT"))
                            return (txResult, "Caster consensus votes invalid or insufficient for exit to BTC.");
                        var burnOk = await ProposalReceipts.Legacy(proposalReceipts, exitBurnHash);
                        if (burnOk == null) return (txResult, BaseBridgeService.NotYetOnBase);
                        if (!burnOk.Value)
                            return (txResult, "Base burn transaction could not be verified.");
                    }
                }
                catch (Exception ex)
                {
                    ErrorLogUtility.LogError($"Failed to validate VBTC_V2_BRIDGE_EXIT_TO_BTC: {ex}", "TransactionValidatorService.VerifyTX()");
                    return (txResult, "Failed to validate bridge exit to BTC transaction.");
                }
            }

            // A refund of a Base burn VFX cannot pay (Globals.BridgeBurnRefundHeight; not a transaction type before it).
            if (txRequest.TransactionType == TransactionType.VBTC_V2_BRIDGE_BURN_REFUND)
            {
                var refundRefusal = await BridgeBurnRefundRules.RefusalAsync(txRequest, blockHeight ?? (Globals.LastBlock.Height + 1), blockHeight, blockTime, proposalReceipts);
                if (refundRefusal != null)
                    return (txResult, refundRefusal);
            }

            if (txRequest.TransactionType == TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC_COMPLETE
                || txRequest.TransactionType == TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC_FAIL)
            {
                if (string.IsNullOrWhiteSpace(txRequest.Data))
                    return (txResult, "Transaction data cannot be null for bridge exit to BTC complete.");

                // Bridge exit completion TX is broadcast by the caster — must be fee-free and carry no VFX amount.
                if (txRequest.Fee != 0M)
                    return (txResult, "Bridge exit to BTC complete must be fee-free (Fee must equal 0).");
                if (txRequest.Amount != 0M)
                    return (txResult, "Bridge exit to BTC complete must carry zero VFX amount.");

                try
                {
                    var jobj = ConsensusData.ParseObjectNoDates(txRequest.Data, dataReaderHeight);
                    var fnName = jobj["Function"]?.ToObject<string>();
                    if (fnName != "VBTCBridgeExitToBTCComplete()" && fnName != "VBTCBridgeExitToBTCFail()")
                        return (txResult, "Invalid Function for bridge exit to BTC complete/fail.");

                    var baseBurnTxHash = jobj["BaseBurnTxHash"]?.ToObject<string>();
                    if (string.IsNullOrEmpty(baseBurnTxHash))
                        return (txResult, "BaseBurnTxHash is required.");

                    // COMPLETE requires BtcTxHash; FAIL requires FailedAllocations
                    if (txRequest.TransactionType == TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC_COMPLETE)
                    {
                        var btcTxHash = jobj["BtcTxHash"]?.ToObject<string>();
                        if (string.IsNullOrEmpty(btcTxHash))
                            return (txResult, "BtcTxHash is required for bridge exit complete.");
                    }
                    else // FAIL
                    {
                        var failedAllocs = jobj["FailedAllocations"];
                        if (failedAllocs == null || failedAllocs.Type != JTokenType.Array || !failedAllocs.HasValues)
                            return (txResult, "FailedAllocations array is required for bridge exit fail.");
                    }

                    if (txRequest.FromAddress != txRequest.ToAddress)
                        return (txResult, "Must be a self-transaction (from == to).");

                    var st = VBTCBridgeBtcExitState.GetByBurnHash(baseBurnTxHash);
                    if (st == null || st.IsComplete)
                        return (txResult, "No pending bridge exit to BTC for this burn hash.");

                    // An exit is closed by the caster that made it, the one that leads its Bitcoin signing: any committee
                    // caster could fail an exit another had paid, and the burn was exited again and paid twice (fifth
                    // review, round 20).
                    if ((blockHeight ?? (Globals.LastBlock.Height + 1)) >= Globals.PathAuditRulesHeight
                        && !string.Equals(txRequest.FromAddress, st.OwnerAddress, StringComparison.Ordinal))
                        return (txResult, "A bridge exit is completed or failed only by the caster that made it.");

                    // Post-gate hardening: only the handler caster may close an exit, a COMPLETE must
                    // name a real-looking Bitcoin txid, and a FAIL may only restore allocations the exit
                    // actually reserved (BlacklistLock has no undo).
                    var closeGateHeight = blockHeight ?? (Globals.LastBlock.Height + 1);
                    if (closeGateHeight >= Globals.BridgeIntraBlockGuardHeight)
                    {
                        // The handler caster: checked before the exit records are read, above.

                        if (txRequest.TransactionType == TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC_COMPLETE)
                        {
                            if (!BridgeTxRules.IsBtcTxIdList(jobj["BtcTxHash"]?.ToObject<string>(), closeGateHeight))
                                return (txResult, "BtcTxHash must be a 32-byte hex transaction id (or, from the path-audit rules, a comma-separated list of them).");
                            // At most one per vault the exit draws on: the txids a completion names are taken as the exit's
                            // payments elsewhere, and a list of other users' withdrawals' txids froze their owners' add-backs
                            // (fifth review, round 22).
                            if (closeGateHeight >= Globals.PathAuditRulesHeight
                                && (jobj["BtcTxHash"]?.ToObject<string>() ?? "").Split(',').Length > BridgeTxRules.VaultsInPlan(st.AllocationsJson, st.SmartContractUID))
                                return (txResult, "A completion names at most one Bitcoin transaction per vault the exit draws on.");
                        }
                        else
                        {
                            List<PoolUnlockAllocation>? failedList;
                            try { failedList = jobj["FailedAllocations"]?.ToObject<List<PoolUnlockAllocation>>(); }
                            catch { failedList = null; }
                            var (failOk, failReason) = BridgeTxRules.CheckFailAllocationsSubset(failedList, st.AllocationsJson);
                            if (!failOk) return (txResult, failReason);
                        }
                    }
                }
                catch (Exception ex)
                {
                    ErrorLogUtility.LogError($"Failed to validate VBTC_V2_BRIDGE_EXIT_TO_BTC_COMPLETE: {ex}", "TransactionValidatorService.VerifyTX()");
                    return (txResult, "Failed to validate bridge exit to BTC complete transaction.");
                }
            }

            if (txRequest.FromAddress.StartsWith("xRBX") && runReserveCheck)
            {
                if (txRequest.TransactionType != TransactionType.TX &&
                    txRequest.TransactionType != TransactionType.RESERVE &&
                    txRequest.TransactionType != TransactionType.NFT_TX &&
                    txRequest.TransactionType != TransactionType.FTKN_TX &&
                    txRequest.TransactionType != TransactionType.TKNZ_TX &&
                    txRequest.TransactionType != TransactionType.SC_TX &&
                    txRequest.TransactionType != TransactionType.VBTC_V2_TRANSFER)
                    return (txResult, "Invalid Transaction Type was selected.");

                if (ReserveFloorRefusal(txRequest, from.Balance) is { } belowTheFloor)
                    return (txResult, belowTheFloor);

                if (ClockRules.ReserveUnlockTimeRefusal(txRequest, blockTime) is { } unlockTimeRefusal)
                    return (txResult, unlockTimeRefusal);
            }

            //Signature Check - Final Check to return true.
            var signatureError = senderChecks.SignatureError(txRequest);
            if (signatureError != null)
                return (txResult, signatureError);

            // At admission it must fit a block with the stored code its judgment reads, too. Last, so that code is summed only
            // for a transaction accepted otherwise; what the rules above read of it is kept.
            if (admissionReads != null)
            {
                await admissionReads.EnterAsync();
                if (LedgerIntegrityRules.BlockReadRefusal(txRequest, carriedReadUnits, dataReaderHeight, out var blockUnits) is { } neverFits)
                    return (txResult, neverFits);
                admissionReads.NoteAccepted(blockUnits, carriedReadUnits);
            }
            txResult = true;
            
            //Return verification result.
            return (txResult, "Transaction has been verified.");

        }

        internal const string NameRecipientTaken = "To Address is already associated with a DNR.";
        internal const string NameAddressTaken = "Address is already associated with an active DNR";
        internal const string ShopIdTaken = "This record has already been inserted to trei. Rejecting.";
        internal const string NegativeFeeReason = "A transaction's fee cannot be negative.";

        internal const string NoWithdrawalRequestPrefix = "No withdrawal request ";
        internal const string WithdrawalStoreRebuildingReason = NoWithdrawalRequestPrefix + "is judged while this node's withdrawal store is being rebuilt.";
        internal static string NoWithdrawalRequestReason(string? requestHash, string? scUID) =>
            $"{NoWithdrawalRequestPrefix}{requestHash} exists on contract {scUID}.";

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> ReportedWithdrawalStoreGaps = new(StringComparer.Ordinal);

        /// <summary>
        /// From the path-audit height: the refusal for a cancellation vote whose withdrawal row this node's table lacks (a
        /// damaged store; an approving vote would cancel the row and refund its escrow, which this node could not do), or
        /// null. In a block it is reported loudly.
        /// </summary>
        internal static string? VoteWithdrawalRowMissing(Transaction vote, long height, bool inBlock)
        {
            if (height < Globals.PathAuditRulesHeight) return null;
            var voted = VBTCWithdrawalCancellation.GetCancellation(ConsensusData.ParseObjectNoDates(vote.Data, height)["CancellationUID"]?.ToObject<string?>() ?? "");
            if (voted == null || VBTCWithdrawalRequest.GetByTransactionHash(voted.WithdrawalRequestHash, voted.SmartContractUID) != null) return null;
            if (inBlock) ReportWithdrawalStoreGap(voted.WithdrawalRequestHash, voted.SmartContractUID, vote);
            return NoWithdrawalRequestReason(voted.WithdrawalRequestHash, voted.SmartContractUID);
        }

        /// <summary>
        /// A block names a withdrawal request this node's table does not hold. A healthy table holds every mined request,
        /// so either the block is invalid or this node's withdrawal store is damaged; this node refuses the block either
        /// way. Said loudly (console and error log, once per request): if peers accept the block, this node has stopped
        /// following the chain and needs its state rebuilt from the blocks: restart with "rebuildstate". A snapshot of the same
        /// store would not heal it, so this refusal does not count toward the automatic snapshot restore.
        /// </summary>
        private static void ReportWithdrawalStoreGap(string? requestHash, string? scUID, Transaction tx)
        {
            if (ReportedWithdrawalStoreGaps.Count >= 1_000) ReportedWithdrawalStoreGaps.Clear();   // logging only: bounded
            if (!ReportedWithdrawalStoreGaps.TryAdd($"{requestHash}|{scUID}", 0)) return;
            var text = $"WITHDRAWAL STORE: block transaction {tx.Hash} ({tx.TransactionType}) names withdrawal request {requestHash} on contract {scUID}, " +
                       "which this node's withdrawal table does not hold. The block is refused. If other nodes accept it, this node's withdrawal store is " +
                       "damaged and it has stopped following the chain: restart it with \"rebuildstate\" (full state rebuild from the blocks).";
            ErrorLogUtility.LogError(text, "TransactionValidatorService.ReportWithdrawalStoreGap()");
            ConsoleWriterService.OutputMarked($"[red]{Spectre.Console.Markup.Escape(text)}[/]");
        }

        internal const string RegisteredBaseAddressReason = "A validator's BaseAddress must be the one its own key derives.";

        /// <summary>
        /// A validator registration or heartbeat that names a BaseAddress names the one its own key (FrostPublicKey, checked
        /// to be the validator's own) derives: the vBTCb validator set knows validators by it, and a chosen address could
        /// be shaped into another contract message. Refused at admission at every height; in blocks from the path-audit
        /// height. Null when it passes.
        /// </summary>
        internal const string DecShopOwnerReason = "A new shop is owned by the address that sends its creation.";
        internal const string TokenOwnerChangeReason = "A token contract's new owner in the data is the transaction's recipient.";

        /// <summary>
        /// From DataOwnerBoundHeight a DecShopCreate()'s Data.OwnerAddress is its sender: the owner is stored from the data,
        /// which the sender's signature covers but no rule tied to the sender, so a shop could be created in another's name.
        /// </summary>
        internal static string? DecShopOwnerRefusal(Transaction tx, DecShop decshop, long height) =>
            height >= Globals.DataOwnerBoundHeight && decshop.OwnerAddress != tx.FromAddress ? DecShopOwnerReason : null;

        /// <summary>
        /// From DataOwnerBoundHeight a TokenContractOwnerChange()'s new owner in the data is the transaction's ToAddress: one
        /// apply path stores the data's owner and the other the recipient, so the two had to be the same address.
        /// </summary>
        internal static string? TokenOwnerChangeRefusal(Transaction tx, string? dataToAddress, long height) =>
            height >= Globals.DataOwnerBoundHeight && dataToAddress != tx.ToAddress ? TokenOwnerChangeReason : null;

        internal static string? RegisteredBaseAddressRefusal(JObject data, long? blockHeight, string? signature)
        {
            var named = data["BaseAddress"]?.ToObject<string>();
            if (string.IsNullOrEmpty(named) || (blockHeight != null && blockHeight.Value < Globals.PathAuditRulesHeight)) return null;
            var key = data["FrostPublicKey"]?.ToObject<string>();
            // A heartbeat may leave its key out (the registry keeps the one it has): the key is then the one that signed
            // this transaction, which the signature check has already tied to the validator's address. Every such
            // heartbeat naming a BaseAddress was refused.
            if (string.IsNullOrEmpty(key)) key = SignerPublicKey(signature);
            string? derived = null;
            try { derived = string.IsNullOrEmpty(key) ? null : Bitcoin.Services.ValidatorEthKeyService.DeriveBaseAddressFromVfxPublicKey(key); } catch { }
            return string.Equals(named.Trim(), derived, StringComparison.OrdinalIgnoreCase) ? null : RegisteredBaseAddressReason;
        }
        /// <summary>The public key a signature script carries ("04" + 128 hex), read as SignatureService.VerifySignature reads it; null if unreadable.</summary>
        private static string? SignerPublicKey(string? sigScript)
        {
            try
            {
                var parts = (sigScript ?? "").Split('.', 2);
                if (parts.Length < 2) return null;
                var hex = SignatureSpelling.KeyHexAsRead(HexByteUtility.ByteToHex(Base58Utility.Base58Decode(parts[1]))); // as VerifySignature reads it
                var pk = VerifiedXCore.EllipticCurve.PublicKey.fromString(HexByteUtility.HexToByte(hex));
                return "04" + Convert.ToHexString(pk.toString()).ToLowerInvariant();
            }
            catch { return null; }
        }
        internal const string BridgeLockDestinationIsAdminTagReason = "A bridge lock's EvmDestination cannot begin with a Base admin message tag.";
        internal const string BridgeLockDestinationNotMintableReason = "A bridge lock's EvmDestination is \"0x\" and 40 hex digits, and not the zero address.";

        /// <summary>
        /// Bridge locks one sender may have waiting in the mempool (policy, not a block rule). Each lock costs every node a
        /// full check at admission and again in its block, and a backlog of them is worked through one at a time.
        /// </summary>
        internal const int MaxPendingBridgeLocksPerSender = 8;
        internal const string VotingEndDateNeedsOffsetReason = "A topic's voting end date must carry a UTC offset.";

        internal const string TopicOwnerHasActiveTopicReason = "Only one active topic per address is allowed.";
        internal const string TopicAdjVoteInMissingReason = "Topic description was missing the Adj Vote in Requirements.";

        /// <summary>
        /// A signed TopicAdd()'s rules from TopicAddDeterministicHeight: each reads only the transaction, the state and the
        /// block's timestamp, so live apply, a rebuild and a replay reach the same verdict (they run in block downloads too).
        /// Under a Validator topic the sender keeps the validator balance after paying; the sender holds no other topic whose
        /// voting is still open at the block's time; an AdjVoteIn topic meets its specs and the 2,800-character limit. Whether
        /// the sender is in this node's adjudicator pool is node-local, so it is judged at admission only. Who has crafted a
        /// block lately and the node's recent-block window are node-local too, and are not rules from the height.
        /// </summary>
        internal static string? TopicAddRefusal(Transaction tx, TopicTrei topic, long? blockTime, bool admission)
        {
            if (topic.VoterType == TopicVoterType.Validator)
            {
                var stAcct = StateData.GetSpecificAccountStateTrei(tx.FromAddress);
                if (stAcct == null)
                    return "Could not locate account in state trei.";
                if (stAcct.Balance - (tx.Amount + tx.Fee) < ValidatorService.ValidatorRequiredAmount())
                    return $"Balance is under {ValidatorService.ValidatorRequiredAmount()}. Topic will not be allowed.";
            }
            if (topic.VoterType == TopicVoterType.Adjudicator && admission && !Globals.AdjNodes.Values.Any(x => x.Address == tx.FromAddress))
                return $"The from addesss ({tx.FromAddress}) is not in the adjudicator pool.";

            var now = ClockRules.TopicOwnerNow(blockTime);
            var owned = TopicTrei.GetSpecificTopicByAddress(tx.FromAddress);
            if (owned != null && owned.Any(t => t.VotingEndDate.ToUniversalTime() >= now))
                return TopicOwnerHasActiveTopicReason;

            if (topic.VoteTopicCategory == VoteTopicCategories.AdjVoteIn)
            {
                AdjVoteInReqs? adjVoteReq;
                try { adjVoteReq = JsonConvert.DeserializeObject<AdjVoteInReqs>(topic.TopicDescription ?? ""); }
                catch (JsonException) { adjVoteReq = null; }
                if (adjVoteReq == null)
                    return TopicAdjVoteInMissingReason;
                if (!VoteValidatorService.ValidateAdjVoteIn(adjVoteReq))
                    return "You did not meet the required specs or information was not completed. This topic has been cancelled.";
                if ((topic.TopicDescription?.Length ?? 0) + (topic.TopicName?.Length ?? 0) > 2800)
                    return "Topic is larger than the 2800 limit.";
            }
            return null;
        }

        /// <summary>
        /// Whether the sender of a VOTE whose Data names <paramref name="function"/> must hold the validator balance after paying, in the block at
        /// <paramref name="height"/>: always from Globals.VoterBalanceAlwaysHeight, below it as the previous releases judged it. The one place in the check
        /// of a transaction that asks whether this node downloads blocks: a rule of a block goes by what every node holds alike.
        /// </summary>
        internal static bool AsksForTheVotersBalance(string? function, long height) => height >= Globals.VoterBalanceAlwaysHeight
            || (function == "TopicVote()" && Globals.BlocksDownloadSlim.CurrentCount != 0 && Globals.BlocksDownloadV2Slim.CurrentCount != 0);

        internal const string VoteTopicIsTopicAddReason = "A voting topic transaction creates a topic: its Function is TopicAdd().";
        internal const string VoteIsTopicVoteReason = "A vote transaction casts a vote on a topic: its Function is TopicVote().";
        internal const string TopicEndDateWithoutOffsetReason = "This topic's voting end date was written without a UTC offset; it cannot be voted on.";

        /// <summary>
        /// Whether the transaction that created <paramref name="topic"/> (in the block at its height) wrote the end of voting
        /// without an offset, or cannot be found. Read from block data, never from the stored date.
        /// </summary>
        internal static bool TopicEndDateWrittenWithoutOffset(TopicTrei topic)
        {
            try
            {
                var block = BlockchainData.GetBlockByHeight(topic.BlockHeight);
                foreach (var t in block?.Transactions ?? new List<Transaction>())
                {
                    if (t.TransactionType != TransactionType.VOTE_TOPIC || string.IsNullOrEmpty(t.Data)) continue;
                    var written = TextReads.ObjectParse(t.Data)["Topic"]?.ToObject<TopicTrei>();
                    if (written != null && written.TopicUID == topic.TopicUID)
                        return written.VotingEndDate.Kind == DateTimeKind.Unspecified;
                }
            }
            catch (Exception ex) { VerifiedXCore.Data.StateData.IsOutOfMemory(ex); }
            return true;
        }

        /// <summary>
        /// Whether a standard (non-private) transaction's carried Hash is the hash of its content, judged for
        /// <paramref name="height"/>. Below Globals.CanonicalInputHeight it accepts the legacy spellings VerifyTX always
        /// has: a whole-number Amount hashed as "N.0", and a zero Amount hashed as "0". From that height Amount and Fee
        /// have one spelling (LedgerIntegrityRules.CanonicalAmountAndFee), and the hash is that of the values carried.
        /// </summary>
        internal static bool StandardHashMatches(Transaction txRequest, long height)
        {
            var newTxn = new Transaction()
            {
                Timestamp = txRequest.Timestamp,
                FromAddress = txRequest.FromAddress,
                ToAddress = txRequest.ToAddress,
                Amount = txRequest.Amount,
                Fee = txRequest.Fee,
                Nonce = txRequest.Nonce,
                TransactionType = txRequest.TransactionType,
                Data = txRequest.Data,
                UnlockTime = txRequest.UnlockTime,
            };

            newTxn.Build();

            if (newTxn.Hash.Equals(txRequest.Hash))
                return true;

            // From the canonical-input height no other spelling is tried: a transaction signed over "0" or "1" is not one
            // carrying 0.0 or 1.0.
            if (height >= Globals.CanonicalInputHeight)
                return false;

            var amountCheck = txRequest.Amount % 1 == 0;
            // A non-whole amount has no other spelling. Re-hashed below as 0, it matched a signature over "0", so a relay
            // could put any fraction on such a transaction; from FractionalAmountRehashHeight it gets no re-hash.
            if (!amountCheck && height >= Globals.FractionalAmountRehashHeight)
                return false;
            var amountFormat = 0M;
            if (amountCheck)
            {
                var amountStr = txRequest.Amount.ToString("0.0");
                amountFormat = decimal.Parse(amountStr);
            }

            var newTxnMod = new Transaction()
            {
                Timestamp = txRequest.Timestamp,
                FromAddress = txRequest.FromAddress,
                ToAddress = txRequest.ToAddress,
                Amount = amountFormat,
                Fee = txRequest.Fee,
                Nonce = txRequest.Nonce,
                TransactionType = txRequest.TransactionType,
                Data = txRequest.Data,
                UnlockTime = txRequest.UnlockTime,
            };

            newTxnMod.Build();

            if (newTxnMod.Hash.Equals(txRequest.Hash))
                return true;

            // NEW-22: the "Amount 0" re-hash below matched a transaction SIGNED with Amount "0" whatever Amount it now
            // carries (the non-integer case above also re-hashed with 0): a relay or producer could raise the amount
            // of any such transaction without breaking its signature. It applies only to a zero amount.
            if (txRequest.Amount != 0M)
                return false;

            var newTxnModZero = new Transaction()
            {
                Timestamp = txRequest.Timestamp,
                FromAddress = txRequest.FromAddress,
                ToAddress = txRequest.ToAddress,
                Amount = 0,
                Fee = txRequest.Fee,
                Nonce = txRequest.Nonce,
                TransactionType = txRequest.TransactionType,
                Data = txRequest.Data,
                UnlockTime = txRequest.UnlockTime,
            };

            newTxnModZero.Build();

            return newTxnModZero.Hash.Equals(txRequest.Hash);
        }

        /// <summary>
        /// Why a multi-contract vBTC withdrawal request or transfer names more inputs than its kind allows, or null: the
        /// limits VerifyTX checks further down, read from the data as those checks read it, for the rules that look up
        /// each input before them, and from Globals.TransferInputsCapHeight the same cap on any vBTC transfer's inputs.
        /// Data it cannot read is left to the transaction's own rules.
        /// </summary>
        internal static string? EntryLimitRefusal(Transaction txRequest, long height)
        {
            if (txRequest.Data == null)
                return null;
            try
            {
                // From Globals.TransferInputsCapHeight a vBTC transfer of any function carries no more inputs than a
                // multi-contract one may: the holder limit (BtcVaultLedger.HolderLimitRefusal) reads them, as it does, and
                // looks up the vault of each. A new rule, not a reordering.
                if (height >= Globals.TransferInputsCapHeight && TransferInputsRead(txRequest) is { Count: > Bitcoin.Services.VBTCService.MaxMultiTransferInputs })
                    return $"A vBTC transfer carries at most {Bitcoin.Services.VBTCService.MaxMultiTransferInputs} inputs.";
                if (txRequest.TransactionType == TransactionType.VBTC_V2_WITHDRAWAL_REQUEST)
                {
                    var jobj = ConsensusData.ParseObjectNoDates(txRequest.Data, height);
                    if (jobj["Function"]?.ToObject<string>() == Bitcoin.Services.VBTCService.MultiWithdrawalFunction
                        && jobj["Inputs"] is JArray inputs && inputs.Count > Bitcoin.Services.VBTCService.MaxMultiWithdrawalInputs)
                        return $"Multi-contract vBTC withdrawal exceeds the maximum of {Bitcoin.Services.VBTCService.MaxMultiWithdrawalInputs} inputs.";
                }
                else if (txRequest.TransactionType == TransactionType.VBTC_V2_TRANSFER)
                {
                    var jobj = ConsensusData.ParseObject(txRequest.Data, height);
                    if (jobj["Function"]?.ToObject<string>() == Bitcoin.Services.VBTCService.MultiTransferFunction && height >= Globals.V2TransferMultiHeight
                        && jobj["Inputs"] is JArray inputs && inputs.Count > Bitcoin.Services.VBTCService.MaxMultiTransferInputs)
                        return $"Multi-contract vBTC transfer exceeds the maximum of {Bitcoin.Services.VBTCService.MaxMultiTransferInputs} inputs.";
                }
            }
            catch (Exception ex)
            {
                VerifiedXCore.Data.StateData.IsOutOfMemory(ex);
                // No refusal here: the transaction's own rules read the same data the same way further down and answer for it.
                ErrorLogUtility.LogError($"Failed to read the entry limit of a {txRequest.TransactionType} transaction: {ex}", "TransactionValidatorService.EntryLimitRefusal()");
            }
            return null;
        }

        /// <summary>
        /// The start of the refusals <see cref="ContractsNamedRefusal"/> gives from the transaction alone, which
        /// BlockValidatorService.IsStateCorruptionSignal leaves out. Its other refusals do not carry it: the committee's
        /// (read from the membership record, which a node behind on it pulls) and a retired kind's (BtcLegacyFreeze).
        /// </summary>
        internal const string ContractsNamedPrefix = "Too many contracts named: ";

        /// <summary>The most contracts a transaction of <paramref name="type"/> names when a wallet or caster makes it (<see cref="ContractsNamedRefusal"/>).</summary>
        internal static int ContractsNamedLimit(TransactionType type) => type switch
        {
            TransactionType.VBTC_V2_TRANSFER => Bitcoin.Services.VBTCService.MaxMultiTransferInputs,
            TransactionType.VBTC_V2_WITHDRAWAL_REQUEST => Bitcoin.Services.VBTCService.MaxMultiWithdrawalInputs,
            _ => PrivateTransactionValidatorService.MaxContractsNamed,
        };

        /// <summary>
        /// Why a transaction that is neither private nor an attestation names more contracts than its kind does when a wallet
        /// or caster makes it, or null. Contracts are counted as LedgerIntegrityRules.ReferencedContractUids counts them with
        /// every value (a number too), before any is looked up. A multi-vault transfer draws on at most MaxMultiTransferInputs
        /// contracts and a multi-vault withdrawal request on at most MaxMultiWithdrawalInputs; every other kind names one or
        /// none, so it is held to the count an unshield or private transfer is held to
        /// (PrivateTransactionValidatorService.MaxContractsNamed). A pool unlock, an exit to Bitcoin, and an exit's completion
        /// or failure name the vault of each lock they draw on: one of these naming more is judged first by its sender, a
        /// caster of the bridge's committee (the refusal is the committee check's own, so a node behind on its membership
        /// record asks for a newer one), and then by <see cref="BridgeVaultsNamedRefusal"/>.
        /// </summary>
        internal static string? ContractsNamedRefusal(Transaction txRequest, long height)
        {
            if (string.IsNullOrEmpty(txRequest.Data))
                return null;
            var limit = ContractsNamedLimit(txRequest.TransactionType);
            var named = LedgerIntegrityRules.ReferencedContractUids(txRequest, anyValue: true);
            if (named.Count <= limit)
                return null;
            if (!NamesAVaultForEachLock(txRequest.TransactionType))
                return $"{ContractsNamedPrefix}a {txRequest.TransactionType} transaction names at most {limit} contracts.";
            // A completion or failure no longer accepted at its height is refused for its type, as BtcLegacyFreeze.Refusal
            // refuses it further down, before anything is read for it.
            if (VerifiedXCore.Bitcoin.Attestation.BtcLegacyFreeze.RetiredTypeRefusal(txRequest, height) is { } retired)
                return retired;
            try
            {
                var (member, notMember) = BridgeTxRules.CheckSubmitter(txRequest.FromAddress, BridgeCasterConsensus.CountingCommitteeForHeight(height));
                if (!member)
                    return notMember;
            }
            catch (Exception ex) when (ex is not VerifiedXCore.Data.NodeStateFaultException)
            {
                // No committee read: refused as the bridge's committee checks refuse when none can be read.
                ErrorLogUtility.LogError($"Failed to read the bridge committee for a {txRequest.TransactionType} transaction: {ex}", "TransactionValidatorService.ContractsNamedRefusal()");
                return BridgeTxRules.CommitteeUnavailableReason;
            }
            return BridgeVaultsNamedRefusal(txRequest, named, height);
        }

        /// <summary>
        /// Why a bridge transaction from a committee caster names a contract that is not the vault of one of its entries, or
        /// more vaults than its kind can draw on, or null. The entries are a pool unlock's or an exit's Allocations, a
        /// failure's FailedAllocations, a completion's BtcWithdrawals. A plan is bounded only by its bytes: the casters'
        /// planner (BridgePoolUnlockService) makes none whose allocations take more than MaxPlanBytes, so an unlock's, an
        /// exit's or a failure's allocations take no more (a failure's are part of its exit's plan). A completion records a
        /// vault with each Bitcoin transaction it pays (BtcTxHash lists them, joined by commas): it names no more vaults than
        /// it names distinct Bitcoin transaction ids, each 64 hex characters, so within its size cap it names a few hundred at most,
        /// as an unlock within MaxPlanBytes does. Nothing here reads this node's state, so every refusal carries
        /// ContractsNamedPrefix.
        /// </summary>
        private static string? BridgeVaultsNamedRefusal(Transaction txRequest, HashSet<string> named, long height)
        {
            var type = txRequest.TransactionType;
            var outside = $"{ContractsNamedPrefix}a {type} transaction names only the vaults of its entries.";
            JObject jobj;
            try { jobj = ConsensusData.ParseObjectNoDates(txRequest.Data, height); }
            catch (Exception ex) when (ex is Newtonsoft.Json.JsonException or ArgumentException or FormatException or InvalidCastException)
            { return outside; }
            var vaults = new HashSet<string>(StringComparer.Ordinal);
            if (type == TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC_COMPLETE)
            {
                List<BtcExitWithdrawalRecord>? records;
                try { records = jobj["BtcWithdrawals"] is JArray listed ? ConsensusData.ToObject<List<BtcExitWithdrawalRecord>>(listed, height) : null; }
                catch (Exception ex) when (ex is Newtonsoft.Json.JsonException or ArgumentException or FormatException or InvalidCastException)
                { records = null; }
                foreach (var record in records ?? new List<BtcExitWithdrawalRecord>())
                    if (!string.IsNullOrEmpty(record?.SmartContractUID)) vaults.Add(record.SmartContractUID);
                if (!named.IsSubsetOf(vaults))
                    return outside;
                // One Bitcoin transaction for each vault: the handler records a vault with each transaction it joins into
                // BtcTxHash. Read from the transaction alone, no exit record.
                // Counted as distinct Bitcoin transaction ids (64 hex characters, as BridgeTxRules.IsBtcTxIdShape reads one):
                // a list of short or repeated entries is no more Bitcoin transactions.
                var paid = (jobj["BtcTxHash"]?.ToObject<string>() ?? "").Split(',')
                    .Where(BridgeTxRules.IsBtcTxIdShape)
                    .Select(t => { var id = t.Trim().ToLowerInvariant(); return id.StartsWith("0x", StringComparison.Ordinal) ? id[2..] : id; })
                    .Distinct(StringComparer.Ordinal).Count();
                return vaults.Count > paid
                    ? $"{ContractsNamedPrefix}a completion names a vault for each Bitcoin transaction it names, at most {paid}."
                    : null;
            }
            var entries = jobj[type == TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC_FAIL ? "FailedAllocations" : "Allocations"];
            List<PoolUnlockAllocation>? allocations;
            try { allocations = entries is JArray array ? ConsensusData.ToObject<List<PoolUnlockAllocation>>(array, height) : null; }
            catch (Exception ex) when (ex is Newtonsoft.Json.JsonException or ArgumentException or FormatException or InvalidCastException)
            { allocations = null; }
            if (allocations == null || allocations.Any(a => a == null))
                return outside;
            if (BridgePoolUnlockService.PlanBytes(allocations) > BridgePoolUnlockService.MaxPlanBytes)
                return $"{ContractsNamedPrefix}a {type} transaction's allocations take at most {BridgePoolUnlockService.MaxPlanBytes} bytes, as the largest plan the casters make.";
            foreach (var allocation in allocations)
                if (!string.IsNullOrEmpty(allocation.SmartContractUID)) vaults.Add(allocation.SmartContractUID);
            return named.IsSubsetOf(vaults) ? null : outside;
        }

        /// <summary>The bridge transactions a committee caster sends that name the vault of each lock they draw on.</summary>
        internal static bool NamesAVaultForEachLock(TransactionType type) =>
            type is TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK or TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC
                or TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC_COMPLETE or TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC_FAIL;

        /// <summary>
        /// The "Inputs" the holder limit reads from a vBTC transfer, found as BtcVaultLedger.HolderLimitRefusal finds them (a
        /// VBTC_V2_TRANSFER, or a transfer function under another type; the object, or the first of an array), or null.
        /// </summary>
        private static JArray? TransferInputsRead(Transaction tx)
        {
            if (tx.TransactionType == TransactionType.VBTC_V2_BRIDGE_UNLOCK || tx.TransactionType == TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK)
                return null;
            try
            {
                var function = LedgerIntegrityRules.DispatchedCall(tx.Data).Function;
                if (tx.TransactionType != TransactionType.VBTC_V2_TRANSFER && function != "TransferVBTCV2()" && function != Bitcoin.Services.VBTCService.MultiTransferFunction)
                    return null;
                // Read with the strict reader; data it refuses is left to the transaction's own rules.
                var token = ConsensusData.Read(tx.Data);
                var obj = token is JArray array ? array.FirstOrDefault() as JObject : token as JObject;
                return obj?["Inputs"] as JArray;
            }
            catch (Exception ex) when (ex is Newtonsoft.Json.JsonException or ArgumentException or FormatException or InvalidCastException)
            { return null; } // unreadable data is refused by the transaction's own rules
        }

        /// <summary>The recipient rule: one of the base sentinels, or a whole address. Null when it passes.</summary>
        internal static string? RecipientError(Transaction txRequest)
        {
            if (txRequest.ToAddress != "Adnr_Base" &&
                txRequest.ToAddress != "DecShop_Base" &&
                txRequest.ToAddress != "Topic_Base" &&
                txRequest.ToAddress != "Vote_Base" &&
                txRequest.ToAddress != "Reserve_Base" &&
                txRequest.ToAddress != "Token_Base" &&
                txRequest.ToAddress != "TW_Base")
            {
                if (!AddressValidateUtility.ValidateAddress(txRequest.ToAddress))
                    return "To Address failed to validate";

                if (txRequest.ToAddress.Length < 32)
                    return "Address length is too short.";
            }
            return null;
        }

        /// <summary>The transaction signature check (over the carried Hash); null when it passes.</summary>
        internal const string HighSReason = "A transaction's signature must have the low form of s.";

        internal static string? SignatureError(Transaction txRequest)
        {
            if (string.IsNullOrEmpty(txRequest.Signature))
                return "Signature cannot be null.";
            // From Globals.CanonicalReadsHeight a transaction's signature has the low form of s: the hash does not cover the
            // signature, and the other form verifies alike, so a relay could store other bytes under the same hash.
            if (SignatureSpelling.JudgedHeight() >= Globals.CanonicalReadsHeight && !SignatureSpelling.HasLowS(txRequest.Signature))
                return HighSReason;
            return SignatureService.VerifySignature(txRequest.FromAddress, txRequest.Hash, txRequest.Signature)
                ? null
                : "Signature Failed to verify.";
        }

        /// <summary>
        /// The hash and signature checks one run of VerifyTX has passed. The run asks for each at several places, and a
        /// check is a function of what it reads alone, so one that passed is answered from here when it is asked again
        /// for the same values judged at the same height. Anything else, and every refusal, is checked in full, so no
        /// answer differs from the check's own.
        /// </summary>
        internal sealed class SenderChecksPassed
        {
            private bool _hashPassed;
            private long _hashHeight;
            private long _timestamp;
            private string? _from;
            private string? _to;
            private decimal _amount;
            private decimal _fee;
            private long _nonce;
            private TransactionType _type;
            private string? _data;
            private long? _unlockTime;
            private string? _hash;

            private bool _signaturePassed;
            private long _signatureJudgedHeight;
            private string? _signedFrom;
            private string? _signedHash;
            private string? _signature;

            /// <summary>StandardHashMatches for <paramref name="tx"/> at <paramref name="height"/>.</summary>
            public bool HashMatches(Transaction tx, long height)
            {
                if (_hashPassed && _hashHeight == height && _timestamp == tx.Timestamp && _from == tx.FromAddress && _to == tx.ToAddress
                    && SameSpelling(_amount, tx.Amount) && SameSpelling(_fee, tx.Fee) && _nonce == tx.Nonce && _type == tx.TransactionType
                    && _data == tx.Data && _unlockTime == tx.UnlockTime && _hash == tx.Hash)
                    return true;
                if (!StandardHashMatches(tx, height))
                    return false;
                (_hashHeight, _timestamp, _from, _to, _amount, _fee) = (height, tx.Timestamp, tx.FromAddress, tx.ToAddress, tx.Amount, tx.Fee);
                (_nonce, _type, _data, _unlockTime, _hash) = (tx.Nonce, tx.TransactionType, tx.Data, tx.UnlockTime, tx.Hash);
                _hashPassed = true;
                return true;
            }

            /// <summary>TransactionValidatorService.SignatureError for <paramref name="tx"/>.</summary>
            public string? SignatureError(Transaction tx)
            {
                // The height the signature's spelling is judged at is the tip's at admission, which can move during a run.
                var judgedHeight = SignatureSpelling.JudgedHeight();
                if (_signaturePassed && _signatureJudgedHeight == judgedHeight && _signedFrom == tx.FromAddress && _signedHash == tx.Hash && _signature == tx.Signature)
                    return null;
                var error = TransactionValidatorService.SignatureError(tx);
                if (error != null)
                    return error;
                (_signatureJudgedHeight, _signedFrom, _signedHash, _signature) = (judgedHeight, tx.FromAddress, tx.Hash, tx.Signature);
                _signaturePassed = true;
                return null;
            }

            /// <summary>The same decimal with the same digits written: 1.0 and 1 are equal and hash differently.</summary>
            private static bool SameSpelling(decimal a, decimal b)
            {
                Span<int> x = stackalloc int[4], y = stackalloc int[4];
                decimal.GetBits(a, x);
                decimal.GetBits(b, y);
                return x.SequenceEqual(y);
            }
        }

        public static async Task BadTXDetected(Transaction Tx)
        {
            Console.WriteLine("A Transaction has failed validation. Would you like to ignore this transaction to move on?");
            AnsiConsole.MarkupLine($"[green]'y'[/] for [green]yes[/] and [red]'n'[/] for [red]no[/]");
            AnsiConsole.MarkupLine($"[yellow]Please note you may need to type 'y' and press enter twice.[/]");

            var answer = Console.ReadLine();

            if(!string.IsNullOrEmpty(answer)) 
            {
                if(answer.ToLower() == "y")
                {
                    var badTx = new BadTransaction {FromAddress = Tx.FromAddress, Hash = Tx.Hash, TransactionType = Tx.TransactionType };
                    var result = BadTransaction.SaveBadTransaction(badTx);
                    if(result)
                    {
                        AnsiConsole.MarkupLine($"[green]Bad Transaction has been added.[/]");
                    }
                    else
                    {
                        AnsiConsole.MarkupLine($"[red]Failed to add bad transaction.[/]");
                    }
                }
            }

        }

        /// <summary>
        /// Validates a bridge allocation plan against current lock state: distinct known locks,
        /// not unlocked/blacklisted, positive amounts within each lock's remaining balance, and a
        /// sum equal to the declared total.
        /// </summary>
        private static (bool Ok, string Reason) ValidateBridgeAllocations(JToken? allocationsToken, decimal totalAmount, long height = 0)
        {
            // From the path-audit height a lock is named by its own id exactly and asked for no more than it holds. A lock's
            // look-up trims its id and ignores case, while the duplicate check (here and across a block) compared ids
            // exactly: "L1" and "l1 " drew on one lock twice, the second draw failed at apply and the part was paid in full
            // anyway, and an expired exit restored both (fourth review, round 11).
            var exact = height >= Globals.PathAuditRulesHeight;
            if (exact && Bitcoin.Attestation.BtcWithdrawals.AllocationFieldsRefusal(allocationsToken) is { } fields) return (false, fields);
            List<PoolUnlockAllocation>? allocations;
            try { allocations = allocationsToken?.ToObject<List<PoolUnlockAllocation>>(); }
            catch (Exception ex) { return (false, $"unparseable allocations: {ApiErrorText.For(ex)}"); }

            if (allocations == null || allocations.Count == 0) return (false, "no allocations");
            var seen = new HashSet<string>(StringComparer.Ordinal);
            // The vaults' key holders are counted once for the whole plan, and each vault is judged once.
            var cannotSignAt = new Bitcoin.Attestation.BtcVaultKeys.CannotSignAt(height);
            decimal sum = 0M;
            foreach (var a in allocations)
            {
                if (a == null || string.IsNullOrWhiteSpace(a.LockId)) return (false, "allocation missing LockId");
                if (!seen.Add(a.LockId)) return (false, $"duplicate lock {a.LockId}");
                if (a.UnlockAmount <= 0M) return (false, $"non-positive amount for lock {a.LockId}");
                // Whole satoshis from the path-audit rules: a fraction let an exit draw just under a satoshi more than
                // the votes' amount, and parts truncated apart paid less than the locks gave up (fifth review, round 15).
                if (exact && Bitcoin.Services.VBTCService.GetVbtcAmountError(a.UnlockAmount, "a bridge allocation") is { } fraction)
                    return (false, fraction);
                var rec = VBTCBridgeLockState.GetByLockId(a.LockId);
                if (rec == null) return (false, $"unknown lock {a.LockId}");
                if (rec.IsUnlocked) return (false, $"lock {a.LockId} already fully unlocked");
                if (rec.IsBlacklisted) return (false, $"lock {a.LockId} is blacklisted");
                // From BridgeAllocationsSignableHeight a lock of a vault whose key cannot sign is not drawn on: an exit part
                // there is never paid, and vBTC unlocked there can be neither withdrawn nor bridged again.
                if (height >= Globals.BridgeAllocationsSignableHeight && cannotSignAt.Refusal(rec.SmartContractUID) is { } cannotSign)
                    return (false, $"lock {a.LockId}: {cannotSign}");
                if (!string.IsNullOrEmpty(a.SmartContractUID) && !string.Equals(a.SmartContractUID, rec.SmartContractUID, StringComparison.Ordinal))
                    return (false, $"lock {a.LockId} contract mismatch");
                if (exact && !string.Equals(a.LockId, rec.LockId, StringComparison.Ordinal))
                    return (false, $"lock {a.LockId} is not named by its own id {rec.LockId}");
                if (a.UnlockAmount > rec.RemainingAmount + (exact ? 0M : 0.00000001M))
                    return (false, $"lock {a.LockId} has {rec.RemainingAmount} remaining, allocation asks {a.UnlockAmount}");
                // From VaultRemainderMinimumHeight a lock on a watched vault is drawn whole or keeps the vault's smallest position.
                if (height >= Globals.VaultRemainderMinimumHeight && Bitcoin.Attestation.BtcVaultLedger.LockRemainderRefusal(rec, a.UnlockAmount) is { } remainder)
                    return (false, remainder);
                sum += a.UnlockAmount;
            }
            if (Math.Abs(sum - totalAmount) > (exact ? 0M : 0.00000001M)) return (false, $"allocation sum {sum} != total {totalAmount}"); // exact from the path-audit rules (round 14)
            if (exact && Bitcoin.Services.VBTCService.GetVbtcAmountError(totalAmount, "a bridge total") is { } totalFraction) return (false, totalFraction);
            return (true, "");
        }

        /// <summary>
        /// A validator's FrostPublicKey, read as the registry reads it, is its own account key (derives its address). A
        /// heartbeat may leave it out (the registry then keeps the one it has); a registration may not.
        /// </summary>
        internal static bool FrostKeyIsOwn(JToken? token, string address, bool required)
        {
            string? key;
            try { key = token?.ToObject<string?>(); } catch { return false; }
            if (string.IsNullOrEmpty(key)) return !required;
            return Bitcoin.FROST.FrostShareCrypto.IsOwnKey(key, address); // one spelling (round 14)
        }

        /// <summary>
        /// A bridge burn's id as a transaction names it: its Base transaction's hash, and from the path-audit rules also
        /// "{hash}:{position}" for one of several burns in that transaction (BaseBridgeService.BurnId; #277). The position is
        /// written plainly (digits, no leading zero), so a burn has one spelling of it.
        /// </summary>
        internal static bool IsValidBurnId(string? id, long height)
        {
            if (IsValidEvmTxHash32(id)) return true;
            if (id == null || height < Globals.PathAuditRulesHeight) return false;
            var colon = id.IndexOf(':');
            if (colon < 0 || !IsValidEvmTxHash32(id[..colon])) return false;
            var position = id[(colon + 1)..];
            // From BridgeBurnOutcomeHeight up to 9 digits, as BaseBridgeService.CanonicalBurnId writes a burn's position: at 3
            // a burn at position 1000 or later in one Base transaction could be neither exited nor refunded.
            var mostDigits = height >= Globals.BridgeBurnOutcomeHeight ? 9 : 3;
            return position.Length > 0 && position.Length <= mostDigits && position.All(c => c >= '0' && c <= '9') && (position == "0" || position[0] != '0');
        }

        private static bool IsValidEvmTxHash32(string? h)
        {
            if (string.IsNullOrEmpty(h)) return false;
            var hex = h.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? h.Substring(2) : h;
            if (hex.Length != 64) return false;
            foreach (var c in hex)
            {
                if (!(c >= '0' && c <= '9') && !(c >= 'a' && c <= 'f') && !(c >= 'A' && c <= 'F'))
                    return false;
            }
            return true;
        }

        /// <summary>Same transparent balance rules as <see cref="TransactionType.VBTC_V2_TRANSFER"/> for a bridge lock debit,
        /// on the vault's state the caller has read.</summary>
        private static async Task<(bool Ok, string Message)> ValidateVbtcTransparentSpendForBridgeLock(
            SmartContractStateTrei scStateTreiRec,
            string fromAddress,
            decimal amount,
            bool blockVerify,
            bool blockDownloads,
            long currentHeight)
        {
            var scUID = scStateTreiRec.SmartContractUID;

            bool isOwner = fromAddress == scStateTreiRec.OwnerAddress;

            decimal ledgerBalance = 0M;
            ledgerBalance = VerifiedXCore.Bitcoin.Attestation.VaultLedgerStore.Balance(scStateTreiRec, fromAddress);

            if (isOwner)
            {
                // Owner ledger: full sum + completed-withdrawal add-back. Transfer debits and
                // bridge locks stay debited; only withdrawal burns (already reflected in the
                // ElectrumX deposit balance) are cancelled out.
                ledgerBalance = Bitcoin.Services.VBTCService.GetOwnerLedgerBalance(scStateTreiRec, fromAddress, currentHeight);

                var deposit = await VbtcOwnerDeposit.CheckAsync(() => Bitcoin.Services.VBTCService.ResolveDepositAddress(scStateTreiRec, null),
                    amount - ledgerBalance, blockDownloads, blockVerify, scStateTreiRec.SmartContractUID, currentHeight); // fund-loss audit item 8
                if (deposit.Status == OwnerDepositStatus.Unverifiable)
                    return (false, VbtcOwnerDeposit.UnverifiableReason);
                decimal depositBalance = deposit.DepositBalance;

                decimal ownerBalance = depositBalance + ledgerBalance;
                if (ownerBalance < amount && deposit.Status != OwnerDepositStatus.Trusted)
                {
                    if (!VbtcOwnerDeposit.LeftToTheProducer(deposit, blockVerify))
                        return (false, $"Insufficient vBTC balance (owner) for bridge lock. Available: {ownerBalance} (deposit: {depositBalance}, ledger: {ledgerBalance}), Requested: {amount}");
                }
            }
            else
            {
                if (ledgerBalance < amount)
                    return (false, $"Insufficient vBTC balance for bridge lock. Available: {ledgerBalance}, Requested: {amount}");

                if (!VerifiedXCore.Bitcoin.Attestation.VaultLedgerStore.HasRows(scStateTreiRec))
                    return (false, $"No vBTC balance found for {fromAddress} in contract {scUID}.");
            }

            return (true, "");
        }

        /// <summary>
        /// The transaction as a block carries it, with the fields no hash covers at their widest: its Height, its stored Id
        /// (each node's own), and its rating and status. The size cap counts them, and at admission they are empty or short:
        /// a transaction admitted just under the cap was over it in the producer's block, which then failed its own check,
        /// and every producer stopped. Admission measures this copy, so what it admits fits in any block.
        /// </summary>
        internal static Transaction AsCarriedInABlock(Transaction tx) => new Transaction
        {
            Id = new LiteDB.ObjectId(int.MinValue, int.MinValue, short.MinValue, int.MinValue),
            Hash = tx.Hash, ToAddress = tx.ToAddress, FromAddress = tx.FromAddress, Amount = tx.Amount, Nonce = tx.Nonce, Fee = tx.Fee,
            Timestamp = tx.Timestamp, Data = tx.Data, UnlockTime = tx.UnlockTime, Signature = tx.Signature,
            Height = long.MaxValue, TransactionType = tx.TransactionType,
            TransactionRating = Enum.GetValues<TransactionRating>().Max(), TransactionStatus = Enum.GetValues<TransactionStatus>().Max(),
        };

        public static Task<bool> VerifyTXSize(Transaction txRequest) =>
            Task.FromResult(VerifyTXSize(txRequest, LedgerIntegrityRules.DefaultMaxTxSizeBytes));

        public static bool VerifyTXSize(Transaction txRequest, int maxSize)
        {
            var txJsonSize = JsonConvert.SerializeObject(txRequest);
            var size = txJsonSize.Length;

            return size <= maxSize;
        }

    }
}
