using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Data
{
    /// <summary>
    /// What the block producer reads of a waiting transaction from its text alone (TransactionData.ProcessTxPool): read once, when
    /// the mempool takes it (MempoolEvictionUtility.NoteInserted) or, for one taken before this node started, when the producer
    /// first looks at it, and kept by hash while it waits; dropped with it. So what a look at a row costs does not depend on
    /// what its sender wrote: the precheck reads state and these facts, and parses nothing again. A dead verdict is kept with
    /// them for as long as the tip it was made at stands. Several facts follow rules that start at a height (<see cref="ReadAt"/>):
    /// a row's facts are read again, once, when the chain passes any activation height (a Globals field named *Height) between
    /// the height they were read at and the next block's. Node-local: a block is judged as before.
    /// </summary>
    internal sealed class CandidateFacts
    {
        /// <summary>The height the text was read at (the next block's when it was read).</summary>
        public long ReadAt { get; }
        public ClockRules.ClockFacts Clock { get; }
        /// <summary>The rest lane's groups (MempoolSizeUtility.GroupsOf).</summary>
        public List<string> Groups { get; }
        /// <summary>The contract the Data names as created, whatever the type (LedgerIntegrityRules.CreationNamedInText).</summary>
        public string? CreationInText { get; }
        /// <summary>The function and the contract the Data names (LedgerIntegrityRules.DispatchedCall).</summary>
        public (string? Function, string? ContractUID) Dispatched { get; }
        internal (string? Key, decimal? Payments, string? Buyer) Sale { get; }
        internal string? LockId { get; }
        internal (string? Uid, string? Recipient)[] Credits { get; } = Array.Empty<(string?, string?)>();
        internal (string? Vault, string? Hash)? Completion { get; }
        internal string? Topic { get; }
        internal decimal? MintAmount { get; }
        /// <summary>The withdrawal key and its actual vaults, even before requests debit the ledger.</summary>
        public (string Id, string[] Vaults)? WithdrawalKey { get; }
        /// <summary>The call that the vault burn and V1 retirement rules see in a payment.</summary>
        internal (string? Function, string? ContractUID) PaymentCall { get; }
        /// <summary>The call the rules on stored contract code read, of any transaction that may read code (<see cref="ReadRuleCall"/>).</summary>
        internal (string? Function, string? ContractUID) RuleCall { get; }
        /// <summary>How many characters the contract's code has that such a transaction carries in its call (SmartContractDeployBinding.ReadPayload).</summary>
        public int CodeChars { get; }
        /// <summary>The function GetSCTXFunctionAndUID reads (the creation refusal's key).</summary>
        public string? ScFunction { get; }
        /// <summary>Whether judging it may read contract code (LedgerIntegrityRules.MayReadContractCode), read at <see cref="ReadAt"/>.</summary>
        public bool MayReadCode { get; }
        /// <summary>A public priority candidate naming a stored body takes a reader's turn even before the block counts that read.</summary>
        public bool ProposalReadsCode { get; }
        /// <summary>Whether the credit check can read a watched vault's ledger even without a code read.</summary>
        public bool MayReadVaultLedger => Dispatched.Function is "TransferVBTCV2()" or "TransferVBTCMultiV2()"
            or "Transfer()" or "Sale_Complete()" or "M_Sale_Complete()" or "Burn()";
        /// <summary>
        /// Whether the checks of a payment with this text read a contract: its code, or a watched vault's ledger. Such a payment takes its
        /// room among the contract calls and not among the ordinary payments, in a block and in the pool.
        /// </summary>
        public bool PaymentReads => MayReadCode || MayReadVaultLedger;
        /// <summary>The ledger debits its apply writes, as the debit guard of a proposal at <see cref="ReadAt"/> reads them (SameBlockDebitGuard.ProposalDebits).</summary>
        public List<(SameBlockDebitGuard.DebitKey Key, decimal Amount)> Debits { get; }
        /// <summary>Why a mempool and a proposal refuse its Data for text written as a date that no date can hold (ConsensusData.DateTextRefusal).</summary>
        public string? DateTextRefusal { get; }
        /// <summary>The token entry its apply credits (SameBlockDebitGuard.TokenCreditOf), read at <see cref="ReadAt"/>.</summary>
        public SameBlockDebitGuard.DebitKey? TokenCredit { get; }
        internal string? CallRecipient { get; }
        internal Bitcoin.Attestation.BtcPaymentBooking.BookingDebit? Booking { get; }
        internal bool IsVaultTransfer { get; }
        internal (string Asset, string? Root, string? FeeRoot)? PoolRoots { get; }
        internal (string Address, string Uid)? TokenEntry { get; }
        /// <summary>Why a mempool and a proposal do not take it in its form or size (BtcAttestTxValidator.FormRefusal, SameBlockDebitGuard.ReserveCallRefusal, TransactionData.NoProducerTakes).</summary>
        public string? FormRefusal { get; }
        /// <summary>The token entries a Recover() names to leave their rows (RecoveryTokens.Leaving), empty for any other.</summary>
        public List<SameBlockDebitGuard.DebitKey> Leaving { get; }
        /// <summary>The key, and whether it moves or calls, block validation's Transfer()/Burn() sibling rule reads (TransactionData.ContractSiblingKey).</summary>
        public (string? Key, bool Moves, bool Call) SiblingKey { get; }
        /// <summary>What the block's one-step-a-contract rules read of it (LedgerIntegrityRules.NftStepTextOf).</summary>
        public LedgerIntegrityRules.NftStepText? NftStep { get; }
        /// <summary>The stored contract whose body it would read (LedgerIntegrityRules.StoredBodyNamedBy), or null.</summary>
        public string? StoredBody { get; }
        /// <summary>How many characters its Data has.</summary>
        public int DataChars { get; }
        /// <summary>How many withdrawals it counts for in a block (BlockWithdrawalCap.CountOf).</summary>
        public int WithdrawalCount { get; }
        /// <summary>The bytes a block counts for it (MempoolSizeUtility.CandidateBytes), as the pool holds it (with its row id).</summary>
        public long Bytes { get; private set; }
        /// <summary>The contract ids its Data and debits name (LedgerIntegrityRules.ReferencedContractUids), as the full check's id rule reads them.</summary>
        public string[] NamedUids { get; }
        /// <summary>Whether it names more contracts than its kind takes, counted as TransactionValidatorService.ContractsNamedRefusal counts them (every value).</summary>
        public bool OverContractsNamed { get; }
        /// <summary>The Bitcoin address a BTC name create or transfer gives its name to, as the producer's pass reads it (TransactionData.NameCallOf); null for any other.</summary>
        public string? BtcNameAddress { get; }
        internal (string? Reason, string? Key) Registration { get; }
        /// <summary>What a registration claims, as the producer keys it (TransactionData.ClaimOf), empty for any other.</summary>
        public string NameClaim { get; }
        /// <summary>The reserve call the pool's passes tell apart (MempoolSizeUtility.ReserveCallOf), empty for any other.</summary>
        public string ReserveCall { get; }
        /// <summary>The offence a piece of evidence records (SlashingEvidence.PendingOf), null for any other.</summary>
        public SlashingEvidence.Pending? Evidence { get; }
        /// <summary>A stalled report as it reads (BtcReport.TryParse), null for any other.</summary>
        public VerifiedXCore.Bitcoin.Attestation.BtcReport? StalledReport { get; }
        /// <summary>What the block's bridge guard reads of a bridge transaction's Data, as plain values (BridgeIntraBlockGuard.ReadOf), null for any other.</summary>
        public VerifiedXCore.Bitcoin.Services.BridgeIntraBlockGuard.Read? BridgeData { get; }
        /// <summary>Why the bridge guard cannot read its Allocations (BridgeIntraBlockGuard.UnreadableAllocationsRefusal), or null.</summary>
        public string? BridgeUnreadable { get; }
        /// <summary>Why it names a lock it does not draw on (BridgeIntraBlockGuard.NamesLockItDoesNotDrawRefusal), or null.</summary>
        public string? BridgeNamesLockNotDrawn { get; }
        /// <summary>The tip at which a proposal last found it waiting: it is then offered behind its lane's others.</summary>
        public string? WaitedAt { get; set; }
        /// <summary>The one tip at which this waiting reader may defer cheaper readers to the shared room.</summary>
        public string? HeldReadersAt { get; set; }

        private (string Tip, string Reason)? _dead;

        private CandidateFacts(Transaction tx, long height)
        {
            System.Threading.Interlocked.Increment(ref _readsForTests);
            ReadingForTests?.Invoke(tx);
            using var faults = NodeStateFaultException.Watching();
            using var once = TextReads.Holding(tx.Data); // each way the facts read the text, read once
            ReadAt = height;
            Clock = Safe(() => ClockRules.ReadClockFacts(tx, height), new ClockRules.ClockFacts(null, null, null, null, null, null, false));
            Groups = MempoolSizeUtility.GroupsOf(tx, height);
            CreationInText = Safe(() => LedgerIntegrityRules.CreationNamedInText(tx), null);
            Dispatched = Safe(() => LedgerIntegrityRules.DispatchedCall(tx.Data, height), (null, null));
            if (tx.TransactionType == TransactionType.VBTC_V2_PAYMENT_BOOKED && Bitcoin.Attestation.BtcPaymentBooking.Active(height))
                Booking = Safe(() => Bitcoin.Attestation.BtcPaymentBooking.ReadDebit(tx.Data), null);
            IsVaultTransfer = Safe(() => SameBlockDebitGuard.IsVbtcTransfer(tx), false);
            // The full private check asks for roots only on spends from the pool, including a separate VFX fee leg.
            if (Privacy.PrivateTransactionTypes.IsZkAuthorizedPrivate(tx.TransactionType)
                && Privacy.PrivateTxPayloadCodec.TryDecode(tx.Data, out var payload, out _) && payload?.Asset is { Length: > 0 } asset)
                PoolRoots = (asset, payload.MerkleRootB64, string.IsNullOrWhiteSpace(payload.FeeInputNullifierB64) ? null : payload.FeeTreeMerkleRoot);
            if (tx.TransactionType == TransactionType.VBTC_V2_BRIDGE_LOCK)
                LockId = Safe(() => ConsensusData.ParseObjectNoDates(tx.Data, height)["LockId"]?.ToObject<string?>(), null);
            if (tx.TransactionType == TransactionType.VBTC_V2_WITHDRAWAL_COMPLETE)
                Completion = Safe<(string?, string?)?>(() =>
                {
                    var data = ConsensusData.ParseObjectNoDates(tx.Data, height);
                    return (data["ContractUID"]?.ToObject<string?>(), data["WithdrawalRequestHash"]?.ToObject<string?>());
                }, null);
            if (tx.TransactionType == TransactionType.NFT_SALE)
                Sale = Safe<(string?, decimal?, string?)>(() =>
                {
                    var data = ConsensusData.ParseObjectNoDates(tx.Data, height);
                    var payments = Dispatched.Function is "Sale_Complete()" or "M_Sale_Complete()"
                        ? data["Transactions"]?.ToObject<List<Transaction>?>()?.Sum(x => x.Amount + x.Fee) : null;
                    return (data["KeySign"]?.ToObject<string?>(), payments, data["NextOwner"]?.ToObject<string?>());
                }, default);
            if (height >= Globals.BlockWriteLimitHeight && LedgerIntegrityRules.ContractCallTypes.Contains(tx.TransactionType))
                CallRecipient = Safe(() => LedgerIntegrityRules.CallRecipient(tx.Data), null);
            // TokenDocumentLimits reads the object form without dates. The recovery token credit has its own later gate.
            if (height >= Globals.PathAuditRulesHeight && LedgerIntegrityRules.ContractFunctionTypes.Contains(tx.TransactionType)
                && Dispatched.Function is "TokenTransfer()" or "TokenMint()" && !string.IsNullOrEmpty(tx.Data))
                TokenEntry = Safe<(string, string)?>(() =>
                {
                    var call = ConsensusData.ParseObjectNoDates(tx.Data, height);
                    var chars = tx.Data.Length + 8;
                    var field = BoundedJson.TextOf(call["Function"], chars) switch
                    {
                        "TokenTransfer()" => "ToAddress",
                        "TokenMint()" => "FromAddress",
                        _ => null
                    };
                    return field != null && BoundedJson.TextOf(call[field], chars) is { Length: > 0 } address
                        && BoundedJson.TextOf(call["ContractUID"], chars) is { Length: > 0 } uid ? (address, uid) : null;
                }, null);
            if (Dispatched.Function == "TokenVoteTopicCast()")
                Topic = Safe(() => ConsensusData.ParseObject(tx.Data, height)["TopicUID"]?.ToObject<string?>(), null);
            if (Dispatched.Function == "TokenMint()")
                MintAmount = Safe(() => ConsensusData.ParseObject(tx.Data, height)["Amount"]?.ToObject<decimal?>(), null);
            if (tx.TransactionType == TransactionType.VBTC_V2_WITHDRAWAL_REQUEST && !string.IsNullOrEmpty(tx.Data))
                WithdrawalKey = Safe(() => ReadWithdrawalKey(tx, height), null);
            if (tx.TransactionType == TransactionType.TX && !string.IsNullOrEmpty(tx.Data))
            {
                var call = Safe(() => SmartContractDeployBinding.ReadPayload(tx.Data, height), default);
                PaymentCall = (call.Function, call.ContractUID);
            }
            ScFunction = Safe(() => TransactionUtility.GetSCTXFunctionAndUID(tx).Item4, null);
            MayReadCode = Safe(() => LedgerIntegrityRules.MayReadContractCode(tx, height), true);
            if (MayReadCode)
            {
                var call = Safe(() => SmartContractDeployBinding.ReadPayload(tx.Data, height), default); // as ReadRuleCall reads it
                (RuleCall, CodeChars) = ((call.Function, call.ContractUID), call.Data?.Length ?? 0);
            }
            // As the debit guard of a proposal at this height reads them (one whose Data it cannot read goes to its full check,
            // and the closing passes leave it out as they would).
            Debits = Safe(() => SameBlockDebitGuard.ProposalDebits(tx, height, out var debits) ? debits : debits, new List<(SameBlockDebitGuard.DebitKey, decimal)>());
            DateTextRefusal = Safe(() => ConsensusData.DateTextRefusal(tx), null);
            TokenCredit = Safe(() => SameBlockDebitGuard.TokenCreditOf(tx, height), null);
            FormRefusal = VerifiedXCore.Bitcoin.Attestation.BtcAttestTx.IsAttestationType(tx.TransactionType)
                ? Safe(() => VerifiedXCore.Bitcoin.Attestation.BtcAttestTxValidator.FormRefusal(tx, height), null)
                : Safe(() => SameBlockDebitGuard.ReserveCallRefusal(tx, forCache: true) ?? TransactionData.NoProducerTakes(tx), null);
            Leaving = Clock.IsRecover ? Safe(() => RecoveryTokens.Leaving(tx, height), new List<SameBlockDebitGuard.DebitKey>()) : new List<SameBlockDebitGuard.DebitKey>();
            SiblingKey = Safe(() => TransactionData.ContractSiblingKey(tx), (null, false, false));
            NftStep = Safe(() => LedgerIntegrityRules.NftStepTextOf(tx, height), null);
            StoredBody = Safe(() => LedgerIntegrityRules.StoredBodyNamedBy(tx, height), null);
            DataChars = tx.Data?.Length ?? 0;
            _textDigest = DigestOf(tx.Data);
            WithdrawalCount = Safe(() => BlockWithdrawalCap.CountOf(tx), 0);
            Bytes = MempoolSizeUtility.CandidateBytes(tx);
            NamedUids = Safe(() => LedgerIntegrityRules.ReferencedContractUids(tx).ToArray(), Array.Empty<string>());
            var mostNamed = TransactionValidatorService.ContractsNamedLimit(tx.TransactionType);
            OverContractsNamed = NamedUids.Length > mostNamed
                || NamedUids.Length > 0 && Safe(() => LedgerIntegrityRules.ReferencedContractUids(tx, anyValue: true).Count > mostNamed, false);
            if (!OverContractsNamed && NamedUids.Length > 0 && (tx.TransactionType == TransactionType.VBTC_V2_TRANSFER
                || Dispatched.Function is "TransferVBTCV2()" or "TransferVBTCMultiV2()" or "Transfer()" or "Sale_Complete()" or "M_Sale_Complete()")
                && tx.TransactionType is not (TransactionType.VBTC_V2_BRIDGE_UNLOCK or TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK))
                Credits = Safe(() =>
                {
                    var credits = new List<(string? Uid, string? Recipient)>();
                    Bitcoin.Attestation.BtcVaultLedger.CollectTransferCredits(tx, credits);
                    return credits.Distinct().Take(Bitcoin.Services.VBTCService.MaxMultiTransferInputs + 1).ToArray();
                }, Credits);
            NameClaim = TransactionData.ClaimOf(tx, forCache: true);
            BtcNameAddress = tx.TransactionType == TransactionType.ADNR ? Safe(() => TransactionData.NameCallOf(tx)?.BtcAddress, null) : null;
            if (tx.TransactionType == TransactionType.ADNR && !Globals.BadADNRTxList.Contains(tx.Hash)
                || tx.TransactionType == TransactionType.DSTR && !Globals.BadDSTList.Contains(tx.Hash))
                Registration = Safe<(string?, string?)>(() =>
                {
                    var call = ConsensusData.ParseObjectNoDates(tx.Data, height);
                    var function = (string?)call["Function"];
                    return (tx.TransactionType, function) switch
                    {
                        (TransactionType.ADNR, "AdnrTransfer()") => (TransactionValidatorService.NameRecipientTaken, tx.ToAddress),
                        (TransactionType.ADNR, "BTCAdnrCreate()" or "BTCAdnrTransfer()") => (TransactionValidatorService.NameAddressTaken, TransactionData.BtcNameTargetAddress(function, call)),
                        (TransactionType.DSTR, "DecShopCreate()") => (TransactionValidatorService.ShopIdTaken, call["DecShop"]?.ToObject<DecShop>()?.UniqueId),
                        _ => default
                    };
                }, default);
            ReserveCall = MempoolSizeUtility.ReserveCallOf(tx, forCache: true);
            // Attestations and the casters' bridge rows name their vault as part of the protocol.
            // Keep their place in the proposal. MayReadCode still describes the block's own checks.
            // Read ReserveCall directly here to avoid consulting the cache while building these facts.
            ProposalReadsCode = !VerifiedXCore.Bitcoin.Attestation.BtcAttestTx.IsAttestationType(tx.TransactionType)
                && !MempoolSizeUtility.IsCasterBridgeTransaction(tx)
                && (MayReadCode || StoredBody != null && (tx.TransactionType == TransactionType.RESERVE
                    ? ReserveCall.Length > 0 : MempoolSizeUtility.PriorityKind(tx)));
            Evidence = tx.TransactionType == TransactionType.VALIDATOR_EVIDENCE ? Safe(() => SlashingEvidence.PendingOf(tx), null) : null;
            StalledReport = tx.TransactionType == TransactionType.VBTC_V2_BTC_STALLED_REPORT
                ? Safe(() => VerifiedXCore.Bitcoin.Attestation.BtcReport.TryParse(tx.Data, out var report, out _) ? report : null, null) : null;
            if (VerifiedXCore.Bitcoin.Services.BridgeIntraBlockGuard.AppliesTo(tx.TransactionType))
            {
                BridgeData = Safe(() => VerifiedXCore.Bitcoin.Services.BridgeIntraBlockGuard.ReadOf(tx, height), null); // plain values, not the document
                BridgeUnreadable = Safe(() => VerifiedXCore.Bitcoin.Services.BridgeIntraBlockGuard.UnreadableAllocationsRefusal(tx, height), null);
                BridgeNamesLockNotDrawn = Safe(() => VerifiedXCore.Bitcoin.Services.BridgeIntraBlockGuard.NamesLockItDoesNotDrawRefusal(tx), null);
            }
            // A reader that answers for whatever fails ("cannot be read") notes a lack of memory. That says nothing of the transaction, and
            // these facts are kept for as long as it waits: none are made, and it is read again when next asked.
            if (faults.LackedMemory)
                throw new NodeStateFaultException($"What {tx.Hash} says could not be read on this node: it was out of memory", faults.Seen);
        }

        /// <summary>The function and the contract the rules on stored contract code read of <paramref name="tx"/> (SmartContractDeployBinding.ReadPayload).</summary>
        internal static (string? Function, string? ContractUID) ReadRuleCall(Transaction tx, long height)
        {
            var call = Safe(() => SmartContractDeployBinding.ReadPayload(tx.Data, height), default);
            return (call.Function, call.ContractUID);
        }

        private static (string Id, string[] Vaults)? ReadWithdrawalKey(Transaction tx, long height)
        {
            var data = ConsensusData.ParseObjectNoDates(tx.Data, height);
            var id = data["UniqueId"]?.ToObject<string?>() ?? tx.Hash;
            if (data["Function"]?.ToObject<string>() != Bitcoin.Services.VBTCService.MultiWithdrawalFunction)
            {
                var vault = data["ContractUID"]?.ToObject<string>();
                return string.IsNullOrEmpty(vault) ? null : (id, new[] { vault });
            }

            var inputs = data["Inputs"]?.ToObject<List<Bitcoin.Models.VBTCV2MultiWithdrawalInput>>();
            if (inputs == null || inputs.Count > Bitcoin.Services.VBTCService.MaxMultiWithdrawalInputs) return null;
            return (id, inputs.Select(input => input.SCUID).ToArray());
        }

        private static T Safe<T>(Func<T> read, T otherwise)
        {
            try { return read(); }
            catch (Exception ex) when (!StateData.IsOutOfMemory(ex)) { return otherwise; } // that one is this node's own, and the facts are kept
        }

        /// <summary>The contract a block at <paramref name="height"/> reads <paramref name="tx"/> as creating (LedgerIntegrityRules.CreatedContractUid).</summary>
        public string? CreatedAt(Transaction tx, long height) =>
            height >= Globals.TypeDefinedFieldsHeight && !LedgerIntegrityRules.ContractFunctionTypes.Contains(tx.TransactionType) ? null : CreationInText;

        /// <summary>The dead verdict made at the tip that stands, or null.</summary>
        public string? DeadAtThisTip() => _dead is { } d && d.Tip == TipNow() ? d.Reason : null;

        public void Dead(string reason) => _dead = (TipNow(), reason);

        internal static string TipNow() => Globals.LastBlock?.Hash ?? (Globals.LastBlock?.Height ?? -1).ToString();

        private static readonly ConcurrentDictionary<string, CandidateFacts> ByHash = new(StringComparer.Ordinal);

        /// <summary>
        /// The facts of <paramref name="tx"/>, read now if it has none yet, or if an activation height lies between the height its
        /// facts were read at and the next block's (the waiting mark is kept).
        /// </summary>
        public static CandidateFacts Of(Transaction tx)
        {
            var height = (Globals.LastBlock?.Height ?? 0) + 1;
            if (string.IsNullOrEmpty(tx?.Hash)) return new CandidateFacts(tx!, height);
            if (ByHash.TryGetValue(tx.Hash, out var held) && SameRules(held.ReadAt, height))
                return held;
            // Read already for this height by the background read (ReadAheadOfTheNextRule): taken over, not read again.
            if (TakeOver(tx.Hash, height) && ByHash.TryGetValue(tx.Hash, out var taken) && SameRules(taken.ReadAt, height))
                return taken;
            var facts = ByHash.GetOrAdd(tx.Hash, _ => new CandidateFacts(tx, height));
            if (SameRules(facts.ReadAt, height))
                return facts;
            // Read again only from the text the kept facts were read from: a copy of the hash with other Data gets facts of its
            // own, not kept, and the waiting row's stay as they are.
            if (!facts.ReadFrom(tx))
                return new CandidateFacts(tx, height);
            var again = new CandidateFacts(tx, height) { WaitedAt = facts.WaitedAt, HeldReadersAt = facts.HeldReadersAt };
            ByHash[tx.Hash] = again;
            return again;
        }

        /// <summary>
        /// Puts the facts read ahead for <paramref name="hash"/> in place of the kept ones, when they hold at <paramref name="height"/>
        /// and the kept ones do not, with the kept ones' waiting mark: nothing is read. The kept facts are written first and the
        /// entry read ahead is dropped after, so the row is never without facts that hold; whichever of a proposal and the
        /// background read takes a row over first, the other finds facts that hold. False when none read ahead hold there.
        /// </summary>
        private static bool TakeOver(string hash, long height)
        {
            if (!Ahead.TryGetValue(hash, out var ahead) || !SameRules(ahead.ReadAt, height)) return false;
            while (true)
            {
                if (ByHash.TryGetValue(hash, out var held))
                {
                    if (SameRules(held.ReadAt, height)) break; // taken over meanwhile, or read again
                    ahead.WaitedAt = held.WaitedAt;
                    ahead.HeldReadersAt = held.HeldReadersAt;
                    if (ByHash.TryUpdate(hash, ahead, held)) break;
                }
                else if (ByHash.TryAdd(hash, ahead)) break;
            }
            Ahead.TryRemove(new KeyValuePair<string, CandidateFacts>(hash, ahead));
            return true;
        }

        /// <summary>Whether the facts held for <paramref name="hash"/>, or those read ahead for it, hold at <paramref name="height"/>.</summary>
        private static bool Current(string hash, long height) =>
            (ByHash.TryGetValue(hash, out var held) && SameRules(held.ReadAt, height))
            || (Ahead.TryGetValue(hash, out var ahead) && SameRules(ahead.ReadAt, height));

        /// <summary>Facts read for the coming rule's height (<see cref="ReadAheadOfTheNextRule"/>), by hash, until that height comes.</summary>
        private static readonly ConcurrentDictionary<string, CandidateFacts> Ahead = new(StringComparer.Ordinal);

        /// <summary>How many blocks before a rule's height the background read reads the pool's facts for it.</summary>
        internal const int ReadAheadBlocks = 3;

        /// <summary>
        /// The next rule height within <see cref="ReadAheadBlocks"/> of the next block's, or null: the background read reads the
        /// pool's facts for it then, so that no proposal at the height reads them.
        /// </summary>
        internal static long? NextRuleHeightAhead()
        {
            var next = (Globals.LastBlock?.Height ?? 0) + 1;
            if (_ruleHeights == null) ReadRuleHeights();
            var i = Array.BinarySearch(_ruleHeights!, next + 1);
            if (i < 0) i = ~i;
            return i < _ruleHeights!.Length && _ruleHeights[i] - next <= ReadAheadBlocks ? _ruleHeights[i] : null;
        }

        /// <summary>
        /// Reads, for the coming rule's height (<see cref="NextRuleHeightAhead"/>), the facts of those of <paramref name="rows"/> not
        /// read for it yet, until <paramref name="mostMs"/> of <paramref name="clock"/> are used. Returns how many are left to read.
        /// </summary>
        internal static int ReadAheadOfTheNextRule(IReadOnlyList<Transaction> rows, long mostMs, Func<long> clock)
        {
            // Facts read ahead for a height that has come are kept first (a proposal at it may count on them), and only those
            // that hold neither at the next block's height nor at the coming rule's are dropped.
            var next = (Globals.LastBlock?.Height ?? 0) + 1;
            foreach (var tx in rows)
                if (!string.IsNullOrEmpty(tx.Hash)) TakeOver(tx.Hash, next);
            var coming = NextRuleHeightAhead();
            foreach (var (hash, read) in Ahead)
                if (!SameRules(read.ReadAt, next) && (coming is not { } h || !SameRules(read.ReadAt, h)))
                    Ahead.TryRemove(new KeyValuePair<string, CandidateFacts>(hash, read));
            if (coming is not { } at) return 0;
            var started = clock();
            var left = 0;
            foreach (var tx in rows.Where(t => !string.IsNullOrEmpty(t.Hash) && !(Ahead.TryGetValue(t.Hash, out var a) && SameRules(a.ReadAt, at))))
            {
                if (clock() - started >= mostMs) { left++; continue; }
                try { Ahead[tx.Hash] = new CandidateFacts(tx, at); }
                catch (Exception ex) { ErrorLogUtility.LogError($"Reading the facts of {tx.Hash} ahead failed: {ex.Message}", "CandidateFacts.ReadAheadOfTheNextRule()"); }
            }
            return left;
        }

        /// <summary>
        /// The facts of <paramref name="tx"/> when this node holds them (a row of its pool), read again if a rule's height was
        /// passed; null for one it holds none of, whose text the caller reads itself.
        /// </summary>
        public static CandidateFacts? Known(Transaction tx)
        {
            if (string.IsNullOrEmpty(tx?.Hash) || !ByHash.TryGetValue(tx.Hash, out var held)) return null;
            // A copy of the hash that does not carry the text the facts were read from (a transaction handed in that its hash
            // check is still to refuse) has none of them: by its length at once, by its digest where the facts would be read again.
            if (held.DataChars != tx.DataLength) return null;
            var height = (Globals.LastBlock?.Height ?? 0) + 1;
            return SameRules(held.ReadAt, height) || Ahead.ContainsKey(tx.Hash) || held.ReadFrom(tx) ? Of(tx) : null;
        }

        /// <summary>
        /// The facts held of <paramref name="tx"/> as they were last read, also when a rule's height was passed since; null when none are held.
        /// It reads no text, so it can be asked of a whole pool under a lock: for where a row waits, not for whether it is valid.
        /// </summary>
        internal static CandidateFacts? AsLastRead(Transaction tx) =>
            !string.IsNullOrEmpty(tx?.Hash) && ByHash.TryGetValue(tx.Hash, out var held) && held.DataChars == tx.DataLength ? held : null;

        /// <summary>Whether <paramref name="tx"/> carries the text these facts were read from (its SHA-256).</summary>
        private bool ReadFrom(Transaction tx) => DataChars == tx.DataLength && _textDigest.AsSpan().SequenceEqual(DigestOf(tx.Data));

        private static byte[] DigestOf(string? text) => System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text ?? ""));

        private readonly byte[] _textDigest;

        /// <summary>The activation heights, sorted: read from Globals when a proposal starts (<see cref="KeepOnly"/>) and on first use.</summary>
        private static long[]? _ruleHeights;

        /// <summary>Fields named *Height that follow the node as it runs and start no rule, with why: never rule heights.</summary>
        internal static readonly IReadOnlyDictionary<string, string> FollowsTheNode = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [nameof(Globals.ValidatorLastBlockHeight)] = "the tip this validator last saw (ValidatorService): it follows the chain",
            [nameof(Globals.ValidatorListSyncedHeight)] = "the height the validator list was last synced to (NetworkValidator): it follows the chain",
        };

        /// <summary>Rule heights the node sets after its start-up, with why: kept among the rule heights.</summary>
        internal static readonly IReadOnlyDictionary<string, string> RulesSetAtRunTime = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [nameof(Globals.CertEnforceHeight)] = "the height caster certificates are enforced from, armed from the caster genesis (CasterMembershipStore)",
        };

        /// <summary>Reads the activation heights again (each proposal; tests and a custom network set them at run time).</summary>
        internal static void ReadRuleHeights() => _ruleHeights = typeof(Globals)
            .GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)
            .Where(f => f.FieldType == typeof(long) && f.Name.EndsWith("Height", StringComparison.Ordinal) && !f.IsLiteral && !FollowsTheNode.ContainsKey(f.Name))
            .Select(f => (long)f.GetValue(null)!)
            .Where(h => h > 0 && h < long.MaxValue)
            .Distinct().OrderBy(h => h).ToArray();

        /// <summary>Whether what was read of a text for height <paramref name="a"/> holds for height <paramref name="b"/>: no rule starts between them.</summary>
        internal static bool SameRules(long a, long b) => a == b || !ARuleStartsBetween(a, b);

        /// <summary>Whether a rule starts at a height in (<paramref name="a"/>, <paramref name="b"/>], whichever is lower.</summary>
        private static bool ARuleStartsBetween(long a, long b)
        {
            var (low, high) = a < b ? (a, b) : (b, a);
            if (_ruleHeights == null) ReadRuleHeights();
            var heights = _ruleHeights!;
            var i = Array.BinarySearch(heights, low + 1);
            if (i < 0) i = ~i;
            return i < heights.Length && heights[i] <= high;
        }

        /// <summary>Whether this node holds the facts of the row with <paramref name="hash"/>.</summary>
        public static bool Holds(string? hash) => !string.IsNullOrEmpty(hash) && ByHash.ContainsKey(hash);

        /// <summary>
        /// Reads the facts of those of <paramref name="rows"/> it holds none of (rows the pool kept over a restart): finality votes,
        /// the Bitcoin attestation's transactions and exit controls first, then the oldest by arrival (MempoolSizeUtility.ArrivalKey),
        /// until <paramref name="mostMs"/> of <paramref name="clock"/> are used (always one). Returns the hashes left unread, those
        /// this node could not read just now among them.
        /// </summary>
        internal static HashSet<string> ReadMissing(IReadOnlyList<Transaction> rows, long mostMs, Func<long> clock)
        {
            // Missing: no facts, or facts read before a rule's height that has come since (and none read ahead for it).
            var height = (Globals.LastBlock?.Height ?? 0) + 1;
            var missing = rows.Where(t => !string.IsNullOrEmpty(t.Hash) && !Current(t.Hash, height)).ToList();
            var left = new HashSet<string>(StringComparer.Ordinal);
            if (missing.Count == 0) return left;
            var started = clock();
            var read = 0;
            foreach (var tx in missing
                .OrderBy(t => VerifiedXCore.Bitcoin.Attestation.BtcAttestTx.IsAttestationType(t.TransactionType) ? 0 : 1)
                .ThenBy(MempoolSizeUtility.ArrivalKey))
            {
                if (read > 0 && clock() - started >= mostMs) { left.Add(tx.Hash); continue; }
                if (!Note(tx)) left.Add(tx.Hash);
                read++;
            }
            return left;
        }

        /// <summary>The facts of <paramref name="tx"/> read now, not kept: for admission to read them before it takes its lock (<see cref="Keep"/>).</summary>
        public static CandidateFacts? ReadAhead(Transaction tx)
        {
            if (string.IsNullOrEmpty(tx?.Hash)) return null;
            try { return new CandidateFacts(tx, (Globals.LastBlock?.Height ?? 0) + 1); }
            catch (Exception ex) { ErrorLogUtility.LogError($"Reading the facts of {tx.Hash} failed: {ex.Message}", "CandidateFacts.ReadAhead()"); return null; }
        }

        /// <summary>Keeps facts read ahead (<see cref="ReadAhead"/>) for the row just taken; reads them now when there are none.</summary>
        public static void Keep(Transaction tx, CandidateFacts? read)
        {
            SenderWaitingLimit.Remember(tx);
            // A row just taken into the pool: facts kept for its hash from another text give way to its own.
            if (!string.IsNullOrEmpty(tx?.Hash) && ByHash.TryGetValue(tx.Hash, out var held) && !held.ReadFrom(tx))
                ByHash.TryRemove(new KeyValuePair<string, CandidateFacts>(tx.Hash, held));
            if (read == null || string.IsNullOrEmpty(tx?.Hash)) { Note(tx!); return; }
            read.Bytes = MempoolSizeUtility.CandidateBytes(tx); // with the id the insert gave it
            ByHash.TryAdd(tx.Hash, read);
        }

        /// <summary>Reads the facts of a transaction the mempool has just taken. False when this node could not: they are read when they are next asked.</summary>
        public static bool Note(Transaction tx)
        {
            try { Of(tx); return true; }
            catch (Exception ex) { ErrorLogUtility.LogError($"Reading the facts of {tx?.Hash} failed: {ex.Message}", "CandidateFacts.Note()"); return false; }
        }

        public static void Forget(string? hash)
        {
            if (!string.IsNullOrEmpty(hash)) { ByHash.TryRemove(hash, out _); Ahead.TryRemove(hash, out _); SenderWaitingLimit.Forget(hash); }
        }

        /// <summary>Drops the facts of every row the pool no longer holds.</summary>
        public static void KeepOnly(ICollection<string> live)
        {
            ReadRuleHeights();
            SenderWaitingLimit.KeepOnly(live);
            foreach (var gone in Ahead.Keys.Where(h => !live.Contains(h)).ToList())
                Ahead.TryRemove(gone, out _);
            foreach (var gone in ByHash.Keys.Where(h => !live.Contains(h)).ToList())
                ByHash.TryRemove(gone, out _);
        }

        internal static int CountForTests => ByHash.Count;
        /// <summary>Test seam: runs as a row's facts are read.</summary>
        internal static Action<Transaction>? ReadingForTests;
        /// <summary>How many times a row's text was read (tests).</summary>
        internal static long ReadsForTests => System.Threading.Interlocked.Read(ref _readsForTests);
        private static long _readsForTests;
        internal static void ForgetAllForTests() { ByHash.Clear(); Ahead.Clear(); _ruleHeights = null; }
    }
}
