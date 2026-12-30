using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Privacy;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Services
{
    /// <summary>
    /// NEW-07 (found by the second independent review; not in the audit; same end state as VX-01): every per-transaction
    /// balance check reads committed state only, so two transactions in ONE block that debit the same holder on the same
    /// contract each pass on their own and together spend more than the holder has. The only cross-transaction
    /// accounting was for typed VBTC_V2_TRANSFER against itself, and for tokens only in a JArray branch wallets never use.
    ///
    /// This guard keeps one running debit per (ledger, contract, holder) across every transaction type whose apply writes
    /// a debit for that holder, and refuses the transaction that takes the total above the committed balance. The same
    /// State is used by block validation, the block proposal and mempool admission, so an honest producer never builds
    /// a block that validation will refuse.
    ///
    /// Scope, by design:
    ///  - A key is checked only once it carries a second debit in the batch (a single debit is exactly the per-transaction
    ///    check already made), so no block that the per-transaction rules accept with one debit per key changes verdict.
    ///  - Owner balances (V1 and V2) are backed by the deposit address and are not a ledger sum; they are not checked here
    ///    (the V2 owner check needs ElectrumX and is bypassed at block validation today).
    /// </summary>
    public static class SameBlockDebitGuard
    {
        public enum LedgerKind { VbtcV2, VbtcV1, Token, Native, ShieldedPool }

        /// <summary>ContractUid of the native VFX key (not a contract).</summary>
        public const string NativeUid = "VFX";

        public readonly record struct DebitKey(LedgerKind Kind, string ContractUid, string Holder);

        public const string ReasonPrefix = "Same-block overspend";

        /// <summary>The reason a vBTC debit is refused for moving or leaving less than a watched vault's smallest position.</summary>
        public const string MinimumPositionPrefix = "Vault position below its minimum";

        /// <summary>Transaction types StateData routes through the smart-contract Function dispatcher.</summary>
        private static bool IsFunctionDispatchType(TransactionType t) =>
            t == TransactionType.NFT_TX || t == TransactionType.NFT_MINT || t == TransactionType.NFT_BURN
            || t == TransactionType.FTKN_MINT || t == TransactionType.FTKN_TX || t == TransactionType.FTKN_BURN
            || t == TransactionType.TKNZ_MINT || t == TransactionType.TKNZ_TX || t == TransactionType.TKNZ_BURN
            || t == TransactionType.SC_MINT || t == TransactionType.SC_TX || t == TransactionType.SC_BURN
            || t == TransactionType.VBTC_V2_CONTRACT_CREATE || t == TransactionType.TKNZ_WD_ARB || t == TransactionType.TKNZ_WD_OWNER;

        /// <summary>
        /// The ledger debits a transaction's apply writes, parsed the way StateData parses them. Unparseable data yields
        /// no debits (apply writes none either).
        /// </summary>
        public static List<(DebitKey Key, decimal Amount)> GetDebits(Transaction tx, long? height = null)
        {
            ReadDebits(tx, height, ReadsAsJudged(height ?? ((Globals.LastBlock?.Height ?? 0) + 1)), out var debits);
            return debits;
        }

        /// <summary>
        /// Whether a block at <paramref name="blockHeight"/> has Data read here as the transaction's own rules read it, and
        /// refused when that fails (<see cref="Globals.SameBlockReadsHeight"/>); at admission and proposal (null) always.
        /// </summary>
        private static bool ReadsAsJudged(long? blockHeight) => blockHeight == null || blockHeight >= Globals.SameBlockReadsHeight;

        /// <summary>
        /// <see cref="GetDebits"/>, and whether the debits could be read. With <paramref name="asJudged"/> Data is read as the
        /// transaction's own rules read it, and the answer is false when that fails or when a transaction whose kind always
        /// moves vBTC names none; without it the answer is always true, with the debits read before a failure.
        /// </summary>
        /// <param name="judgedAt">The height Data is read at when it is known already; else <paramref name="height"/>, or the tip + 1.</param>
        private static bool ReadDebits(Transaction tx, long? height, bool asJudged, out List<(DebitKey Key, decimal Amount)> debits, long? judgedAt = null) =>
            ReadDebits(tx, height, asJudged, proposal: height == null, out debits, judgedAt);

        /// <summary>
        /// The debits a proposal for the block at <paramref name="height"/> reads (as admission and a proposal read them: Data as
        /// the transaction's own rules read it), and whether they could be read: what the block producer reads once of a row for
        /// that height (Data.CandidateFacts), which the guard of a proposal at it reads the same.
        /// </summary>
        internal static bool ProposalDebits(Transaction tx, long height, out List<(DebitKey Key, decimal Amount)> debits) =>
            ReadDebits(tx, height, asJudged: true, proposal: true, out debits);

        private static bool ReadDebits(Transaction tx, long? height, bool asJudged, bool proposal, out List<(DebitKey Key, decimal Amount)> debits, long? judgedAt = null)
        {
            // The height the transaction is judged at, never its own Height field: a sender sets that, and only block
            // validation overwrites it. A withdrawal request carrying "Height": 1 was counted as no debit at admission and
            // in the block builder, which then built blocks its own check refused; two such requests stopped every
            // producer (fifth review, round 17). In block validation the field is the block's height, which is passed.
            var judged = judgedAt ?? height ?? ((Globals.LastBlock?.Height ?? 0) + 1);
            debits = new List<(DebitKey, decimal)>();
            if (tx == null || string.IsNullOrEmpty(tx.FromAddress))
                return true;

            // Native VFX: every non-coinbase, non-ZK transaction's apply debits Amount + Fee from the sender's Balance,
            // while VerifyTX compares each transaction alone with the committed balance. Honest admission and proposal
            // already sum a sender's pending transactions (DoubleSpendReplayCheck); block validation did not, so a
            // producer could include spends that together exceed the balance (third review).
            if (tx.FromAddress != "Coinbase_TrxFees" && tx.FromAddress != "Coinbase_BlkRwd"
                && !Privacy.PrivateTransactionTypes.IsZkAuthorizedPrivate(tx.TransactionType))
            {
                // An NFT sale completion's apply also debits the buyer for the inner payments (seller, royalty payee)
                // on top of the outer Amount + Fee (Amount is 0 there). One entry per transaction, so a lone sale is
                // judged only by the per-transaction rules (fourth review: sale + VFX send in one block went negative).
                var native = tx.Amount + tx.Fee + SaleCompletionPayments(tx, judged);
                if (native > 0M)
                    debits.Add((new DebitKey(LedgerKind.Native, NativeUid, tx.FromAddress), native));
            }

            // Fund-loss audit item 1: an unshield / private transfer debits its shielded pool's supply. The per-transaction
            // supply floor reads committed state, so two in one block each passed against the same supply. Judged at
            // the height the guard is given (round 17); before PrivateTxSupplyRulesHeight the pool was never judged.
            if (Privacy.PrivateTransactionTypes.IsZkAuthorizedPrivate(tx.TransactionType))
            {
                var zkHeight = judged;
                if (zkHeight >= Globals.PrivateTxSupplyRulesHeight && !string.IsNullOrEmpty(tx.Data)
                    && PrivateTxPayloadCodec.TryDecode(tx.Data, out var zkPayload, out _))
                {
                    var poolDebit = Privacy.PrivateTxSupplyRules.PoolDebit(tx, zkPayload);
                    if (poolDebit > 0M)
                        debits.Add((new DebitKey(LedgerKind.ShieldedPool, zkPayload.Asset, Privacy.PrivacyConstants.ShieldedPoolAddress), poolDebit));
                }
                return true;
            }

            var beforeData = debits.Count;
            if (string.IsNullOrEmpty(tx.Data))
                return true;

            try
            {
                switch (tx.TransactionType)
                {
                    case TransactionType.VBTC_V2_TRANSFER:
                        // Reserve (xRBX) sends debit at unlock, but their balance check already nets pending sends,
                        // so they are counted here too (the single-flight rule refuses a second one anyway).
                        foreach (var (uid, amt) in Bitcoin.Services.VBTCService.GetVbtcV2TransferOutflows(tx, judged))
                            debits.Add((new DebitKey(LedgerKind.VbtcV2, uid, tx.FromAddress), amt));
                        return !asJudged || debits.Count > beforeData;

                    case TransactionType.VBTC_V2_WITHDRAWAL_REQUEST:
                    {
                        // The request debits (escrow) only from WithdrawalEscrowHeight on; earlier requests were burned
                        // at COMPLETE, so counting them here would refuse historical blocks the apply accepts. Judged at
                        // the height the guard is given, never the transaction's own Height field (round 17).
                        if (!Bitcoin.Models.VBTCWithdrawalRequest.EscrowAppliesTo(judged))
                            return true;
                        foreach (var (uid, amt) in Bitcoin.Services.VBTCService.GetVbtcV2WithdrawalOutflows(tx, judged, asWritten: asJudged && proposal))
                            debits.Add((new DebitKey(LedgerKind.VbtcV2, uid, tx.FromAddress), amt));
                        return !asJudged || debits.Count > beforeData;
                    }

                    case TransactionType.VBTC_V2_PAYMENT_BOOKED:
                    {
                        // A booking debits its booked request's requester on the vault it names, as the request would; one of a request
                        // on the chain only when that was refunded.
                        if (Bitcoin.Attestation.BtcPaymentBooking.Active(judged)
                            && Bitcoin.Attestation.BtcPaymentBooking.TryParse(tx.Data, out var booking, out _) && booking != null
                            && Bitcoin.Attestation.BtcPaymentBooking.DebitOf(booking) is { } booked)
                            debits.Add((new DebitKey(LedgerKind.VbtcV2, booking.ContractUID, booked.Requester), booked.Amount));
                        return true;
                    }

                    case TransactionType.VBTC_V2_BRIDGE_LOCK:
                    {
                        var jobj = asJudged ? ConsensusData.ParseObjectNoDates(tx.Data, judged) : JObject.Parse(tx.Data);
                        var uid = jobj["ContractUID"]?.ToObject<string?>();
                        var amt = jobj["Amount"]?.ToObject<decimal?>();
                        if (!string.IsNullOrEmpty(uid) && amt is > 0)
                            debits.Add((new DebitKey(LedgerKind.VbtcV2, uid, tx.FromAddress), amt.Value));
                        return !asJudged || debits.Count > beforeData;
                    }

                    case TransactionType.VBTC_V2_SHIELD:
                        if (PrivateTxPayloadCodec.TryDecode(tx.Data, out var payload, out _)
                            && !string.IsNullOrWhiteSpace(payload.VbtcContractUid) && payload.VbtcTransparentAmount is > 0)
                            debits.Add((new DebitKey(LedgerKind.VbtcV2, payload.VbtcContractUid, tx.FromAddress), payload.VbtcTransparentAmount.Value));
                        return true;
                }

                if (!IsFunctionDispatchType(tx.TransactionType))
                    return true;

                // Same Function resolution as StateData: first element of a JArray, else a JObject.
                string? function = null;
                JToken? arrayElement = null;
                JObject? obj = null;
                var strict = ConsensusData.IsStrict(judged);
                if (strict)
                {
                    // From StrictDataReaderHeight read once by the strict reader, as the validator and the apply read it.
                    if (!ConsensusData.TryRead(tx.Data, out var root, out _))
                        return !asJudged || !ConsensusData.IsJsonShaped(tx.Data); // plain text calls nothing
                    arrayElement = root is JArray { Count: > 0 } calls ? calls[0] : null;
                    obj = root as JObject;
                    function = LedgerIntegrityRules.CallOf(root).Function;
                }
                else try
                {
                    var arr = JsonConvert.DeserializeObject<JArray>(tx.Data);
                    arrayElement = arr?[0];
                    function = (string?)arrayElement?["Function"];
                }
                catch (Exception ex) when (!StateData.IsOutOfMemory(ex)) { arrayElement = null; }

                if (!strict && arrayElement == null)
                {
                    try { obj = JObject.Parse(tx.Data); function = obj["Function"]?.ToObject<string?>(); }
                    catch (Exception ex) when (!StateData.IsOutOfMemory(ex)) { return !asJudged || !ConsensusData.IsJsonShaped(tx.Data); }
                }

                switch (function)
                {
                    case "TransferVBTCV2()":
                    {
                        // Apply parses a JObject only and debits tx.FromAddress.
                        var o = obj ?? ConsensusData.ParseObject(tx.Data, judged);
                        var uid = o["ContractUID"]?.ToObject<string?>();
                        var amt = o["Amount"]?.ToObject<decimal?>();
                        if (!string.IsNullOrEmpty(uid) && amt is > 0)
                            debits.Add((new DebitKey(LedgerKind.VbtcV2, uid, tx.FromAddress), amt.Value));
                        break;
                    }
                    case "TransferCoin()":
                    {
                        // Apply accepts either shape and debits tx.FromAddress.
                        var src = arrayElement ?? obj;
                        var uid = (string?)src?["ContractUID"];
                        var amt = (decimal?)src?["Amount"];
                        if (!string.IsNullOrEmpty(uid) && amt is > 0)
                            debits.Add((new DebitKey(LedgerKind.VbtcV1, uid, tx.FromAddress), amt.Value));
                        break;
                    }
                    case "TransferCoinMulti()":
                    {
                        // Apply parses a JObject only and debits each input's holder.
                        var o = obj ?? ConsensusData.ParseObject(tx.Data, judged);
                        var inputs = o["Inputs"]?.ToObject<List<VBTCTransferInput>?>();
                        if (inputs != null)
                            foreach (var input in inputs)
                                if (!string.IsNullOrEmpty(input?.SCUID) && !string.IsNullOrEmpty(input.FromAddress) && input.Amount > 0)
                                    debits.Add((new DebitKey(LedgerKind.VbtcV1, input.SCUID, input.FromAddress), input.Amount));
                        break;
                    }
                    case "TokenTransfer()":
                    case "TokenBurn()":
                    {
                        // Apply parses a JObject only and debits the data's FromAddress (bound to the signer, NEW-04).
                        var o = obj ?? ConsensusData.ParseObject(tx.Data, judged);
                        var uid = o["ContractUID"]?.ToObject<string?>();
                        var from = o["FromAddress"]?.ToObject<string?>();
                        var amt = o["Amount"]?.ToObject<decimal?>();
                        if (!string.IsNullOrEmpty(uid) && !string.IsNullOrEmpty(from) && amt is > 0)
                            debits.Add((new DebitKey(LedgerKind.Token, uid, from), amt.Value));
                        break;
                    }
                }
            }
            catch (Exception ex) when (asJudged ? StateData.IsTransactionDataFault(ex) : !StateData.IsOutOfMemory(ex)) { return !asJudged; }
            return true;
        }

        /// <summary>The debits judging reads for a block at <paramref name="blockHeight"/>, or at admission and proposal (null).</summary>
        private static List<(DebitKey Key, decimal Amount)> JudgedDebits(Transaction tx, long? blockHeight)
        {
            ReadDebits(tx, blockHeight, ReadsAsJudged(blockHeight), out var debits);
            return debits;
        }

        /// <summary>
        /// The committed balance the per-transaction checks compare a debit against, or null when the key is not a
        /// ledger balance (contract owner) and is left to the per-transaction rules.
        /// </summary>
        public static decimal? CommittedBalance(DebitKey key)
        {
            if (key.Kind == LedgerKind.ShieldedPool)
                return Privacy.PrivateTxSupplyRules.CommittedSupply(key.ContractUid, (Globals.LastBlock?.Height ?? 0) + 1); // ContractUid holds the asset ("VFX", "VBTC:…"); admission height
            if (key.Kind == LedgerKind.Native)
            {
                // No account: VerifyTX allows that only for TKNZ_WD_ARB (arbiters); not judged here.
                var account = StateData.GetSpecificAccountStateTrei(key.Holder);
                if (account == null) return null;
                // Reserve accounts must keep 0.5 VFX (VerifyTX's reserve rule); the per-block total honours it too.
                return key.Holder.StartsWith("xRBX") ? account.Balance - 0.5M : account.Balance;
            }

            if (key.Kind == LedgerKind.Token)
            {
                var account = StateData.GetSpecificAccountStateTrei(key.Holder);
                return account?.TokenAccounts?.FirstOrDefault(x => x.SmartContractUID == key.ContractUid)?.Balance ?? 0M;
            }

            var sc = SmartContractStateTrei.GetSmartContractState(key.ContractUid);
            if (sc == null)
                return 0M;
            if (key.Holder == sc.OwnerAddress)
                return null;

            var ledger = VerifiedXCore.Bitcoin.Attestation.VaultLedgerStore.Balance(sc, key.Holder);

            // Reserve sends defer their ledger debit to unlock; their pending rows are written at block apply on every
            // node, so netting them is deterministic (same as the VBTC_V2_TRANSFER checks).
            if (key.Kind == LedgerKind.VbtcV2 && key.Holder.StartsWith("xRBX"))
                ledger -= ReserveTransactions.GetPendingVBTCTransferTotal(key.Holder, key.ContractUid);

            return ledger;
        }

        /// <summary>
        /// Mempool admission and block proposal only (never block validation): a vBTC V2 OWNER's balance is its deposit
        /// address's confirmed BTC (ElectrumX) plus its owner ledger, the same figure the per-transaction admission check
        /// uses. Honest nodes therefore neither admit nor propose two owner debits that together exceed it; block
        /// validation keeps trusting the producer for owners (ElectrumX is not consensus state).
        /// <para>A balance this node could not read (its own fault) is none of 0: at admission it is thrown, so there is no verdict. A
        /// proposal goes on without it, and the transaction waits for a later block.</para>
        /// </summary>
        public static decimal? PolicyBalance(DebitKey key)
        {
            var committed = CommittedBalance(key);
            if (committed.HasValue || key.Kind != LedgerKind.VbtcV2)
                return committed;

            // A plain node relaying a peer's transaction does not judge owners (validators do).
            if (!Bitcoin.Services.ElectrumCheckScope.MayQueryElectrum)
                return null;
            Exception? failed = null;
            try
            {
                var admission = Bitcoin.Services.ElectrumCheckScope.Current == Bitcoin.Services.ElectrumCheckMode.PeerAdmission;
                var more = 0M;
                var (ok, available, error) = Bitcoin.Services.VBTCService.TryGetAvailableTransparentVbtcBalance(key.ContractUid, key.Holder, mayBeMore: btc => more = btc, failed: ex => failed = ex).GetAwaiter().GetResult();
                // What there may be besides counts when a validator admits a peer's transaction, and not in a block
                // proposal: the transactions that wait for it are together no more than there can be.
                if (ok)
                    return admission ? available + more : available;
                // No Electrum answer: a validator admitting a peer's transaction does not judge it (block proposal
                // will); otherwise use the ledger-only lower bound, so a debit the ledger covers is not dropped.
                if (Bitcoin.Services.VbtcOwnerDeposit.IsUnverifiable(error))
                    return admission ? null : available;
            }
            catch (Exception ex) { failed = ex; }
            if (StateData.IsNodeLocalFault(failed) && Bitcoin.Services.ElectrumCheckScope.Current != Bitcoin.Services.ElectrumCheckMode.BlockProposal)
                throw new NodeStateFaultException($"The balance of {key.Holder} on {key.ContractUid} could not be read on this node: {failed!.Message}", failed);
            return 0M;
        }

        /// <summary>
        /// vBTC ledgers live on the contract record, which is looked up through LiteDB's default collation (case is
        /// ignored), so "ABC:1" and "abc:1" debit the same rows. Keys use the stored record's UID. Token balances are
        /// matched to the UID ordinally (validator and apply alike), so case variants there are separate balances.
        /// </summary>
        public static DebitKey Canonical(DebitKey key, Dictionary<string, string>? cache = null)
        {
            if (key.Kind == LedgerKind.Token || key.Kind == LedgerKind.Native || key.Kind == LedgerKind.ShieldedPool)
                return key;
            if (cache == null || !cache.TryGetValue(key.ContractUid, out var uid))
            {
                uid = SmartContractStateTrei.GetSmartContractHeader(key.ContractUid)?.SmartContractUID ?? key.ContractUid;
                if (cache != null) cache[key.ContractUid] = uid;
            }
            return key with { ContractUid = uid };
        }

        public sealed class State
        {
            private readonly Func<DebitKey, decimal?> _balanceOf;
            internal Dictionary<DebitKey, decimal> Spent { get; } = new();
            internal Dictionary<DebitKey, int> Count { get; } = new();
            internal Dictionary<string, string> CanonicalUids { get; } = new(StringComparer.Ordinal);
            internal HashSet<string> Senders { get; } = new(StringComparer.Ordinal);
            internal HashSet<string> Hashes { get; } = new(StringComparer.Ordinal);
            internal HashSet<string> Swept { get; } = new(StringComparer.Ordinal);
            /// <summary>Reserves with a Register() already in this block (from PathAuditRulesHeight).</summary>
            internal HashSet<string> Registered { get; } = new(StringComparer.Ordinal);
            /// <summary>The token entries this block's recoveries may take off a row (RecoveryTokens.Leaving).</summary>
            internal HashSet<DebitKey> Leaving { get; } = new();
            /// <summary>The same entries by the row that holds them (<see cref="OnItsRow"/>), as a credit finds it.</summary>
            private readonly HashSet<DebitKey> _leavingRows = new();
            /// <summary>The token entries this block's transfers and mints credit (TokenCredit), by row.</summary>
            private readonly HashSet<DebitKey> _tokenCredits = new();
            private readonly Dictionary<string, string> _rowKeys = new(StringComparer.Ordinal);

            /// <summary>
            /// A token entry with its holder named as the account row does. The apply and the room check find a row through the
            /// store's collation, which ignores case, and two valid addresses may differ in case alone: they are one row. An
            /// address with no row yet stands for itself. Each address is looked up once for the block.
            /// </summary>
            private DebitKey OnItsRow(DebitKey entry)
            {
                if (!_rowKeys.TryGetValue(entry.Holder, out var row))
                    _rowKeys[entry.Holder] = row = StateData.GetSpecificAccountStateTrei(entry.Holder)?.Key ?? entry.Holder;
                return entry with { Holder = row };
            }

            internal void AddLeaving(List<DebitKey> entries)
            {
                Leaving.UnionWith(entries);
                _leavingRows.UnionWith(entries.Select(OnItsRow));
            }

            internal void AddTokenCredit(DebitKey? entry) { if (entry.HasValue) _tokenCredits.Add(OnItsRow(entry.Value)); }
            internal bool IsCredited(DebitKey entry) => _tokenCredits.Count > 0 && _tokenCredits.Contains(OnItsRow(entry));
            internal bool LeavesTheRow(DebitKey entry) => _leavingRows.Count > 0 && _leavingRows.Contains(OnItsRow(entry));
            /// <summary>What the block's pool unlocks credit each vBTC V2 holder so far (from Globals.VaultRemainderMinimumHeight).</summary>
            internal Dictionary<DebitKey, decimal> Credited { get; } = new();
            private readonly Dictionary<DebitKey, decimal?> _balances = new();

            /// <summary>The height of the block being validated; null at admission and proposal (NEW-27).</summary>
            public long? BlockHeight { get; init; }

            /// <summary>Senders whose registration or heartbeat in this block starts a validator bond: their stake is held from the block's start (ValidatorBond.StartsBond).</summary>
            public HashSet<string> BondStarting { get; } = new(StringComparer.Ordinal);

            /// <summary>Consensus state (block validation).</summary>
            public State() : this(CommittedBalance) { }
            public State(Func<DebitKey, decimal?> balanceOf) { _balanceOf = balanceOf; }
            /// <summary>Admission / proposal: also judges vBTC V2 owners (see <see cref="PolicyBalance"/>).</summary>
            public static State ForPolicy() => new State(PolicyBalance);

            internal decimal? BalanceOf(DebitKey key)
            {
                if (!_balances.TryGetValue(key, out var b))
                {
                    // The shielded pool's supply is judged at the block's height (block validation) or at tip + 1.
                    b = key.Kind == LedgerKind.ShieldedPool
                        ? Privacy.PrivateTxSupplyRules.CommittedSupply(key.ContractUid, BlockHeight ?? ((Globals.LastBlock?.Height ?? 0) + 1))
                        : AttestedOwnerBalance(key) ?? _balanceOf(key);
                    // A bonded validator's stake is not there to be spent: its sends in one block are added up
                    // against what is above the stake.
                    if (key.Kind == LedgerKind.Native && b.HasValue)
                        b -= ValidatorBond.LockedAmount(key.Holder, BlockHeight ?? ((Globals.LastBlock?.Height ?? 0) + 1));
                    _balances[key] = b;
                }
                // A bond that starts in this block holds the stake from the block's start.
                if (key.Kind == LedgerKind.Native && b.HasValue && BondStarting.Contains(key.Holder))
                    return b - ValidatorService.ValidatorRequiredAmount();
                return b;
            }

            /// <summary>
            /// Whether a waiting transaction that debits <paramref name="debits"/> alone takes more of any balance than state holds,
            /// so no block takes it now. A reserve's own calls need not leave it the 0.5 VFX its balance here is less: a Recover()
            /// that is still good must count. The balance of a vault's owner that rests on an Electrum answer is not judged: without the
            /// answer it reads too low, and a debit that is still good would not be counted.
            /// </summary>
            internal bool TakesMoreThanHeld(TransactionType type, List<(DebitKey Key, decimal Amount)> debits) =>
                type != TransactionType.RESERVE && debits.GroupBy(d => Canonical(d.Key, CanonicalUids)).Any(d => HeldInState(d.Key) is { } held && d.Sum(x => x.Amount) > held);

            private decimal? HeldInState(DebitKey key)
            {
                if (key.Kind != LedgerKind.VbtcV2) return BalanceOf(key);
                if (!_restsOnElectrum.TryGetValue(key, out var asked))
                    _restsOnElectrum[key] = asked = CommittedBalance(key) == null && AttestedOwnerBalance(key) == null;
                return asked ? null : BalanceOf(key);
            }

            private readonly Dictionary<DebitKey, bool> _restsOnElectrum = new();

            /// <summary>
            /// The owner of a vault whose Bitcoin is attested has a balance in state like any holder, so its debits within
            /// one block are added up in block validation too (for other vaults the owner is judged at admission and
            /// proposal only, see <see cref="PolicyBalance"/>). Null for every other key.
            /// </summary>
            private decimal? AttestedOwnerBalance(DebitKey key)
            {
                if (key.Kind != LedgerKind.VbtcV2) return null;
                var sc = SmartContractStateTrei.GetSmartContractState(key.ContractUid);
                if (sc == null || key.Holder != sc.OwnerAddress || !Bitcoin.Attestation.BtcAttestBalance.IsAttestedVault(sc.SmartContractUID))
                    return null;
                var balance = Bitcoin.Services.VBTCService.AttestedOwnerSpendable(sc, key.Holder, BlockHeight ?? ((Globals.LastBlock?.Height ?? 0) + 1));
                // Reserve sends debit at unlock; their pending rows are netted as they are for a reserve holder.
                if (key.Holder.StartsWith("xRBX"))
                    balance -= ReserveTransactions.GetPendingVBTCTransferTotal(key.Holder, key.ContractUid);
                return balance;
            }
        }

        /// <summary>
        /// Adds a transaction's debits to the batch. Returns false (state untouched) when any holder's total on a contract,
        /// counting this transaction, is above its committed balance and that key now carries more than one debit.
        /// </summary>
        public static (bool Ok, string Reason) TryRegister(Transaction tx, State state)
        {
            // Debits that add up past the largest decimal are more than any balance holds: an overspend, refused like one.
            try { return Register(tx, state, facts: null); }
            catch (OverflowException) { return (false, $"{ReasonPrefix}: {tx?.FromAddress} debits more within block than a balance can hold."); }
        }

        /// <summary>
        /// <see cref="TryRegister(Transaction, State)"/> of a pending transaction passed without its Data, judged from what
        /// <paramref name="facts"/> read from its data (<see cref="DataFacts.Of"/>), for the pool's check at admission.
        /// </summary>
        private static (bool Ok, string Reason) TryRegister(Transaction tx, State state, DataFacts facts)
        {
            try { return Register(tx, state, facts); }
            catch (OverflowException) { return (false, $"{ReasonPrefix}: {tx?.FromAddress} debits more within block than a balance can hold."); }
        }

        /// <summary>
        /// What judging a transaction reads from its Data, read once: its debits, whether it is a reserve's Recover() or
        /// Register(), a pool unlock's shares, whether it is a vBTC transfer. Each is read as <see cref="Register"/> reads
        /// it, at <c>height</c> (the tip + 1 when not given), so it holds for one tip of the chain, and for most kinds longer
        /// (<see cref="FactsWhileItWaits"/>). <c>Reads</c> is false when what it moves could not be read.
        /// </summary>
        internal sealed record DataFacts(bool Reads, List<(DebitKey Key, decimal Amount)> Debits, bool IsSweep, bool IsReserveRegister,
            List<(string ContractUid, string Holder, decimal Share)> PoolUnlockShares, bool IsVbtcTransfer, List<DebitKey> Leaving)
        {
            internal static DataFacts Of(Transaction tx, long? height) => Of(tx, height, height ?? ((Globals.LastBlock?.Height ?? 0) + 1));

            /// <summary><see cref="Of(Transaction, long?)"/> with the height given that Data is read at, whatever the tip is by now.</summary>
            internal static DataFacts Of(Transaction tx, long? height, long judgedAt)
            {
                var shares = judgedAt < Globals.VaultRemainderMinimumHeight || tx.TransactionType != TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK
                    ? new List<(string, string, decimal)>()
                    : Bitcoin.Attestation.BtcVaultLedger.PoolUnlockShares(tx, judgedAt);
                var reads = ReadDebits(tx, height, ReadsAsJudged(height), out var debits, judgedAt);
                return new DataFacts(reads, debits, IsReserveRecover(tx, height), SameBlockDebitGuard.IsReserveRegister(tx, height), shares, SameBlockDebitGuard.IsVbtcTransfer(tx), RecoveryTokens.Leaving(tx, judgedAt));
            }
        }

        /// <summary>
        /// The <see cref="DataFacts"/> of waiting transactions whose judging reads their Data, by hash (which covers the
        /// Data), for the tip they were read at: the pool's check reads such a transaction's Data once for each tip, not once
        /// for every later transaction of its sender. Node-local.
        /// </summary>
        internal static readonly Data.PerTipCache<DataFacts> WaitingFacts = new();

        /// <summary>
        /// The facts of waiting transactions that rest on their Data and on the <see cref="ReadingRules"/> alone, not on the state:
        /// each one's Data is read once for as long as it waits. Read again for each tip, the first transaction of a sender after
        /// every block cost what all its waiting ones carry. Bounded; one it has no room for is read once for each tip. Node-local.
        /// </summary>
        private static readonly Utilities.TwoGenerationCache<(string Hash, ReadingRules Rules), DataFacts> FactsWhileItWaits =
            new(Globals.MaxMempoolEntries, 16L * 1024 * 1024, static facts => 256 + facts.Debits.Sum(d => 64L + 2L * (d.Key.ContractUid.Length + d.Key.Holder.Length)));

        /// <summary>Every rule with a height that <see cref="ReadDebits"/> reads Data by outside a block: one more is named here too, or what waits across its height is judged as before it.</summary>
        private readonly record struct ReadingRules(bool Strict, bool DatesAsText, bool RequestsDebit, bool PoolIsJudged, bool SalesAsApplied)
        {
            internal static ReadingRules At(long height) => new(ConsensusData.IsStrict(height), height >= Globals.DataDatesAsTextHeight,
                Bitcoin.Models.VBTCWithdrawalRequest.EscrowAppliesTo(height), height >= Globals.PrivateTxSupplyRulesHeight, height >= Globals.SalePaymentsReadAsAppliedHeight);
        }

        /// <summary>A booking's debit depends on whether its request was refunded; every other kind's is in its Data.</summary>
        private static bool RestsOnItsDataAlone(TransactionType type) => DebitsReadData(type) && type != TransactionType.VBTC_V2_PAYMENT_BOOKED;

        /// <summary>Tests only: how often <see cref="FactsOf"/> read a waiting transaction whole.</summary>
        internal static long WaitingReadsForTests;

        private static (bool Ok, string Reason) Register(Transaction tx, State state, DataFacts? facts)
        {
            if (tx == null || state == null)
                return (true, "");
            // NEW-24: the same signed transaction may appear only once in a block - nothing refused a repeat, so a producer
            // could apply a victim's payment N times (the nonce rule is inactive).
            if (!string.IsNullOrEmpty(tx.Hash) && state.Hashes.Contains(tx.Hash))
                return (false, $"{ReasonPrefix}: transaction {tx.Hash} appears more than once in the block.");
            if (!string.IsNullOrEmpty(tx.Hash))
                state.Hashes.Add(tx.Hash);
            // Whitelisted transactions skip VerifyTX; they are not judged here either (NEW-27: only in block validation and
            // only with the content their hash commits to).
            if (LedgerIntegrityRules.IsHonoredWhitelistEntry(tx, state.BlockHeight))
                return (true, "");

            // A reserve Recover() sweeps every balance of the reserve to its recovery address, a debit of the whole
            // balance that per-transaction checks (committed state) cannot see: a reserve send in the same block wrote a
            // fresh Pending row after the sweep and paid out again at unlock. Recover() must be the only transaction
            // from its reserve in the block.
            var sender = tx.FromAddress ?? "";
            if (facts == null && ReadsAsJudged(state.BlockHeight) && !ReadReserveFunction(tx, state.BlockHeight, out _))
                return (false, $"{TransactionValidatorService.UnreadableDataPrefix}the reserve call it makes.");
            var isSweep = facts?.IsSweep ?? IsReserveRecover(tx, state.BlockHeight);
            if (state.Swept.Contains(sender))
                return (false, $"{ReasonPrefix}: {sender} is swept by Recover() in this block; no other transaction from it may share the block.");
            if (isSweep && state.Senders.Contains(sender))
                return (false, $"{ReasonPrefix}: Recover() must be the only transaction from {sender} in its block.");

            // A token entry a Recover() may take off a row, and a debit or a credit of that entry, do not share a block,
            // whichever comes first (RecoveryTokens.Leaving). Not among this transaction's debits: they are not its sender's, and
            // each would count as a contract it names. The ids are exact, as those of the debits are (NEW-10).
            var leaving = facts?.Leaving ?? RecoveryTokens.Leaving(tx, state.BlockHeight ?? ((Globals.LastBlock?.Height ?? 0) + 1));
            if (leaving.FirstOrDefault(state.Spent.ContainsKey) is { ContractUid: not null } spentHere)
                return (false, $"{ReasonPrefix}: {spentHere.Holder} debits token {spentHere.ContractUid} in this block, which Recover() names to leave it.");
            if (leaving.FirstOrDefault(state.IsCredited) is { ContractUid: not null } creditedHere)
                return (false, $"{ReasonPrefix}: {creditedHere.Holder} is credited token {creditedHere.ContractUid} in this block, which Recover() names to leave it.");
            // Not read from a pending transaction's facts: those are of this sender's own, and a Recover() shares a block with none of them.
            var tokenCredit = facts == null ? TokenCredit(tx, state.BlockHeight ?? ((Globals.LastBlock?.Height ?? 0) + 1)) : null;
            if (tokenCredit is { } entry && state.LeavesTheRow(entry))
                return (false, $"{ReasonPrefix}: a Recover() in this block names token {entry.ContractUid} to leave {entry.Holder}; no credit of it may share the block.");

            // A reserve registers its recovery account once: the check reads committed state, so two Register() of one
            // reserve in a block both passed and the last applied replaced the first's recovery account. From the
            // path-audit rules a block carries one Register() per reserve (the producer keeps the first).
            var isRegister = (facts?.IsReserveRegister ?? IsReserveRegister(tx, state.BlockHeight)) && (state.BlockHeight ?? ((Globals.LastBlock?.Height ?? 0) + 1)) >= Globals.PathAuditRulesHeight;
            if (isRegister && state.Registered.Contains(sender))
                return (false, $"{ReasonPrefix}: {sender} registers its recovery account more than once in this block.");

            // A registration or heartbeat that starts a bond: what its sender has already sent in this block must
            // have left the stake, and what it sends after is judged against what is above the stake.
            if (!state.BondStarting.Contains(sender) && ValidatorBond.StartsBond(tx, state.BlockHeight ?? ((Globals.LastBlock?.Height ?? 0) + 1)))
            {
                var native = Canonical(new DebitKey(LedgerKind.Native, NativeUid, sender), state.CanonicalUids);
                state.Spent.TryGetValue(native, out var sentAlready);
                var whole = state.BalanceOf(native);
                var stake = ValidatorService.ValidatorRequiredAmount();
                if (whole.HasValue && sentAlready > whole.Value - stake)
                    return (false, $"{ReasonPrefix}: {sender} starts a validator bond in this block and sends {sentAlready} VFX in it; {stake} VFX of its {whole.Value} must stay.");
                state.BondStarting.Add(sender);
            }

            // From VaultRemainderMinimumHeight a pool unlock's credit counts in what a holder has left after the block's
            // other transactions, whichever comes first: a holder ends the block with nothing or at least a watched vault's
            // smallest position, as each debit alone already leaves it.
            var credits = facts == null ? PoolUnlockCredits(tx, state)
                : facts.PoolUnlockShares.Select(c => (Canonical(new DebitKey(LedgerKind.VbtcV2, c.ContractUid, c.Holder), state.CanonicalUids), c.Share)).ToList();
            foreach (var (key, share) in credits)
            {
                state.Spent.TryGetValue(key, out var spent);
                var held = state.BalanceOf(key) - spent + CreditedSoFar(state, key) + share;
                if (held > 0M && held < Bitcoin.Attestation.BtcVaultLedger.MinPositionBtc)
                    return (false, $"{MinimumPositionPrefix}: a pool unlock of {share} on vault {key.ContractUid} leaves {key.Holder} {held} after the block's other transactions; a holder keeps nothing or at least {Bitcoin.Attestation.BtcVaultLedger.MinPositionBtc} vBTC.");
            }

            var debits = facts?.Debits;
            if (debits == null && !ReadDebits(tx, state.BlockHeight, ReadsAsJudged(state.BlockHeight), out debits))
                return (false, $"{TransactionValidatorService.UnreadableDataPrefix}what it moves.");
            if (debits.Count == 0)
            {
                AddCredits(state, credits);
                state.AddLeaving(leaving);
                state.AddTokenCredit(tokenCredit);
                state.Senders.Add(sender);
                if (isSweep) state.Swept.Add(sender);
                if (isRegister) state.Registered.Add(sender);
                return (true, "");
            }

            var byKey = debits.Select(d => (Key: Canonical(d.Key, state.CanonicalUids), d.Amount))
                .GroupBy(d => d.Key).Select(g => (Key: g.Key, Sum: g.Sum(d => d.Amount), N: g.Count())).ToList();

            foreach (var (key, sum, n) in byKey)
            {
                if (state.Leaving.Contains(key))
                    return (false, $"{ReasonPrefix}: a Recover() in this block names token {key.ContractUid} to leave {key.Holder}; no debit of it may share the block.");
                state.Spent.TryGetValue(key, out var spent);
                state.Count.TryGetValue(key, out var count);
                if (count + n < 2 && !(key.Kind == LedgerKind.Native && state.BondStarting.Contains(key.Holder)))
                    continue;
                var balance = state.BalanceOf(key);
                if (balance.HasValue && spent + sum > balance.Value)
                    return (false, $"{ReasonPrefix}: {key.Holder} debits {spent + sum} of {key.Kind} {key.ContractUid} within block; balance {balance.Value}.");
            }

            // A watched vault's positions are nothing or at least its minimum (from Globals.VaultMinimumPositionHeight),
            // judged on what the holder has left after the block's earlier debits, so two debits in one block cannot
            // leave between them what neither may leave alone. Every vBTC debit of every type comes through here.
            var judgedAt = state.BlockHeight ?? ((Globals.LastBlock?.Height ?? 0) + 1);
            if (judgedAt >= Globals.VaultMinimumPositionHeight)
            {
                var isTransfer = facts?.IsVbtcTransfer ?? IsVbtcTransfer(tx);
                foreach (var (key, sum, _) in byKey)
                {
                    if (key.Kind != LedgerKind.VbtcV2) continue;
                    state.Spent.TryGetValue(key, out var spent);
                    var available = state.BalanceOf(key) - spent;
                    var refusal = Bitcoin.Attestation.BtcVaultLedger.PositionRefusal(key.ContractUid, key.Holder, available, sum, isTransfer, judgedAt);
                    // From VaultRemainderMinimumHeight what the holder has left counts the block's pool unlocks to it too
                    // (only a credit to a holder of a watched vault, never its owner, is recorded): the debit itself is
                    // judged as above, and the credit only adds a refusal of what is left.
                    var credited = CreditedSoFar(state, key);
                    var left = available + credited - sum;
                    if (refusal == null && credited > 0M && left > 0M && left < Bitcoin.Attestation.BtcVaultLedger.MinPositionBtc)
                        refusal = $"A holder on vault {key.ContractUid} keeps nothing or at least {Bitcoin.Attestation.BtcVaultLedger.MinPositionBtc} vBTC; with this block's pool unlocks to it, moving {sum} leaves {left}.";
                    if (refusal != null)
                        return (false, $"{MinimumPositionPrefix}: {refusal}");
                }
            }

            // Every new total is worked out before any is kept, so a transaction that is refused leaves none behind.
            var totals = byKey.Select(d => (d.Key, Spent: (state.Spent.TryGetValue(d.Key, out var spent) ? spent : 0M) + d.Sum,
                Count: (state.Count.TryGetValue(d.Key, out var count) ? count : 0) + d.N)).ToList();
            foreach (var (key, spent, count) in totals)
            {
                state.Spent[key] = spent;
                state.Count[key] = count;
            }
            AddCredits(state, credits);
            state.AddLeaving(leaving);
            state.AddTokenCredit(tokenCredit);
            state.Senders.Add(sender);
            if (isSweep) state.Swept.Add(sender);
            if (isRegister) state.Registered.Add(sender);
            return (true, "");
        }

        /// <summary>
        /// Proposal: whether a transaction debits or credits a token entry that a Recover() already taken names to leave its row
        /// (<paramref name="taken"/>'s <see cref="State.Leaving"/>, from RecoveryTokens.Leaving). Such a transaction and the
        /// Recover() do not share a block (<see cref="DropSameBlockOverspends"/>), so it waits for a later block.
        /// </summary>
        internal static bool TouchesEntryARecoverLeaves(Transaction tx, State taken, long height, IEnumerable<(DebitKey Key, decimal Amount)>? debits = null, DebitKey? credit = null, bool creditRead = false)
        {
            if (taken.Leaving.Count == 0 || tx == null) return false;
            if ((debits ?? GetDebits(tx, height)).Any(d => taken.Leaving.Contains(Canonical(d.Key, taken.CanonicalUids))))
                return true;
            return (creditRead ? credit : TokenCredit(tx, height)) is { } entry && taken.LeavesTheRow(entry);
        }

        /// <summary>The token entry <paramref name="tx"/>'s apply credits (a transfer's payee's, a mint's owner's), as <see cref="TouchesEntryARecoverLeaves"/> reads it.</summary>
        internal static DebitKey? TokenCreditOf(Transaction tx, long height) => TokenCredit(tx, height);

        /// <summary>
        /// The token entry a transaction's apply credits, read as the apply reads it (StateData.TokenTransfer and TokenMint): a
        /// transfer's payee's, a mint's owner's. From the height a recovery names tokens (RecoveryTokens.Active); null below it and
        /// for every other transaction (a token deploy credits a contract no row holds yet).
        /// </summary>
        private static DebitKey? TokenCredit(Transaction tx, long height)
        {
            if (!RecoveryTokens.Active(height) || !IsFunctionDispatchType(tx.TransactionType) || string.IsNullOrEmpty(tx.Data)) return null;
            var payee = LedgerIntegrityRules.DispatchedCall(tx.Data, height).Function switch { "TokenTransfer()" => "ToAddress", "TokenMint()" => "FromAddress", _ => null };
            if (payee == null) return null;
            try
            {
                var data = ConsensusData.ParseObject(tx.Data, height);
                return data["ContractUID"]?.ToObject<string?>() is { Length: > 0 } uid && data[payee]?.ToObject<string?>() is { Length: > 0 } holder
                    ? new DebitKey(LedgerKind.Token, uid, holder) : null;
            }
            catch (Exception ex) when (ex is JsonException or ArgumentException or FormatException or InvalidCastException) { return null; }   // refused by VerifyTX
        }

        /// <summary>
        /// A pool unlock's credits to holders of watched vaults (BtcVaultLedger.PoolUnlockShares), keyed as debits are, from
        /// Globals.VaultRemainderMinimumHeight; none below it and for every other transaction.
        /// </summary>
        private static List<(DebitKey Key, decimal Share)> PoolUnlockCredits(Transaction tx, State state)
        {
            var judgedAt = state.BlockHeight ?? ((Globals.LastBlock?.Height ?? 0) + 1);
            var credits = new List<(DebitKey, decimal)>();
            if (judgedAt < Globals.VaultRemainderMinimumHeight || tx.TransactionType != TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK)
                return credits;
            foreach (var (uid, holder, share) in Bitcoin.Attestation.BtcVaultLedger.PoolUnlockShares(tx, judgedAt))
                credits.Add((Canonical(new DebitKey(LedgerKind.VbtcV2, uid, holder), state.CanonicalUids), share));
            return credits;
        }

        private static decimal CreditedSoFar(State state, DebitKey key) => state.Credited.TryGetValue(key, out var credited) ? credited : 0M;

        private static void AddCredits(State state, List<(DebitKey Key, decimal Share)> credits)
        {
            foreach (var (key, share) in credits)
                state.Credited[key] = CreditedSoFar(state, key) + share;
        }

        /// <summary>
        /// Mempool admission: the smallest-position rule <see cref="TryRegister"/> applies (from
        /// Globals.VaultMinimumPositionHeight), for this transaction alone on committed balances; null when it holds. The
        /// block producer and every block apply the rule through TryRegister, so a transaction admitted without it was
        /// reported as sent and then left out of every block.
        /// </summary>
        public static string? MinimumPositionRefusal(Transaction tx)
        {
            if (tx == null) return null;
            var state = State.ForPolicy();
            var judgedAt = state.BlockHeight ?? ((Globals.LastBlock?.Height ?? 0) + 1);
            if (judgedAt < Globals.VaultMinimumPositionHeight || LedgerIntegrityRules.IsHonoredWhitelistEntry(tx, state.BlockHeight))
                return null;
            var isTransfer = IsVbtcTransfer(tx);
            var byKey = JudgedDebits(tx, state.BlockHeight).Where(d => d.Key.Kind == LedgerKind.VbtcV2)
                .GroupBy(d => Canonical(d.Key, state.CanonicalUids));
            foreach (var debit in byKey)
            {
                // The rule holds only on a vault the chain watches (PositionRefusal answers null for any other), so the
                // balance, which for another contract's owner runs the contract's code for its deposit address, is not
                // asked there: the answer is the same without it.
                if (!Bitcoin.Attestation.BtcAttestBalance.IsAttestedVault(debit.Key.ContractUid)) continue;
                var refusal = Bitcoin.Attestation.BtcVaultLedger.PositionRefusal(debit.Key.ContractUid, debit.Key.Holder, state.BalanceOf(debit.Key), debit.Sum(d => d.Amount), isTransfer, judgedAt);
                if (refusal != null)
                    return $"{MinimumPositionPrefix}: {refusal}";
            }
            return null;
        }

        /// <summary>Whether a transaction moves vBTC V2 to another holder (single or multi), as GetDebits reads it.</summary>
        internal static bool IsVbtcTransfer(Transaction tx)
        {
            if (tx.TransactionType == TransactionType.VBTC_V2_TRANSFER) return true;
            if (!IsFunctionDispatchType(tx.TransactionType)) return false;
            var function = LedgerIntegrityRules.DispatchedCall(tx.Data).Function;
            return function == "TransferVBTCV2()" || function == "TransferVBTCMultiV2()";
        }

        /// <summary>The buyer debits StateData.CompleteSaleSmartContract writes beyond the outer transaction.</summary>
        public static decimal SaleCompletionPayments(Transaction tx, long? height = null) =>
            SalePaidTransactions(tx, height).Sum(p => p.Tx.Amount + p.Tx.Fee);

        /// <summary>
        /// The inner transactions StateData.CompleteSaleSmartContract pays, as it selects them: with the data's Royalty
        /// flag true, the first "1/2" (seller) and first "2/2" (royalty payee); otherwise the first one (seller). From
        /// Globals.SalePaymentsReadAsAppliedHeight the Data is read as the apply reads it (ConsensusData.ParseObjectNoDates):
        /// read with date parsing on, an inner payment whose Data looked like a date was rewritten in the node's time zone
        /// and could gain or lose its tag, so nodes in different zones picked different payments. <paramref name="height"/>
        /// is the height the sale is judged at (the tip + 1 when not given).
        /// </summary>
        public static List<(Transaction Tx, bool ToRoyaltyPayee)> SalePaidTransactions(Transaction tx, long? height = null)
        {
            var paid = new List<(Transaction, bool)>();
            if (tx?.TransactionType != TransactionType.NFT_SALE || string.IsNullOrEmpty(tx.Data))
                return paid;
            try
            {
                var judged = height ?? ((Globals.LastBlock?.Height ?? 0) + 1);
                var jobj = judged >= Globals.SalePaymentsReadAsAppliedHeight ? ConsensusData.ParseObjectNoDates(tx.Data, judged) : JObject.Parse(tx.Data);
                var function = jobj["Function"]?.ToObject<string?>();
                if (function != "Sale_Complete()" && function != "M_Sale_Complete()")
                    return paid;
                var inner = jobj["Transactions"]?.ToObject<List<Transaction>?>();
                if (inner == null || inner.Count == 0)
                    return paid;
                if (jobj["Royalty"]?.ToObject<bool?>() == true)
                {
                    var toSeller = inner.FirstOrDefault(x => (x?.Data ?? "").Contains("1/2"));
                    var toPayee = inner.FirstOrDefault(x => (x?.Data ?? "").Contains("2/2"));
                    if (toSeller != null) paid.Add((toSeller, false));
                    if (toPayee != null) paid.Add((toPayee, true));
                    return paid;
                }
                if (inner[0] != null) paid.Add((inner[0], false));
            }
            catch (Exception ex) when (!StateData.IsOutOfMemory(ex)) { }
            return paid;
        }

        public static bool IsReserveRegister(Transaction tx, long? blockHeight = null) =>
            ReadReserveFunction(tx, blockHeight, out var function) && function == "Register()";

        /// <summary>
        /// The function a reserve transaction calls (null when it names none, and for every other type); false when its Data does
        /// not read. In a block below <see cref="Globals.SameBlockReadsHeight"/> read with date-shaped text turned into dates,
        /// otherwise (at admission and proposal, <paramref name="blockHeight"/> null, always) as its own rules read it.
        /// </summary>
        private static bool ReadReserveFunction(Transaction? tx, long? blockHeight, out string? function) =>
            ReadReserveFunction(tx, blockHeight, proposal: false, out function);

        /// <summary>Whether <paramref name="tx"/> is a reserve's Recover(), read as a proposal for the block at <paramref name="height"/> reads it.</summary>
        internal static bool IsReserveRecoverInAProposalAt(Transaction tx, long height) =>
            ReadReserveFunction(tx, height, proposal: true, out var function) && function == "Recover()";

        private static bool ReadReserveFunction(Transaction? tx, long? blockHeight, bool proposal, out string? function)
        {
            function = null;
            if (tx?.TransactionType != TransactionType.RESERVE || string.IsNullOrEmpty(tx.Data))
                return true;
            try
            {
                var data = proposal || ReadsAsJudged(blockHeight)
                    ? ConsensusData.ParseObjectNoDates(tx.Data, blockHeight ?? ((Globals.LastBlock?.Height ?? 0) + 1)) : JObject.Parse(tx.Data);
                function = data["Function"]?.ToObject<string?>();
                return true;
            }
            catch (Exception ex) when (!StateData.IsOutOfMemory(ex)) { return false; }
        }

        /// <summary>
        /// Whether <paramref name="incoming"/>, a reserve's verified Recover(), takes the place of <paramref name="waiting"/>, a
        /// Recover() of the same reserve already in the pool: when the waiting one can no longer be valid (its recovery
        /// signature is more than ten minutes old, as VerifyTX judges it) or the incoming one is good for longer (<see cref="CallLapsesAt"/>), as one
        /// signed later is. A copy signed at the same time does not displace the one waiting. Node-local (the pool's).
        /// </summary>
        public static bool ReplacesWaitingRecover(Transaction incoming, Transaction waiting)
        {
            var waitingSigned = RecoverSignatureTime(waiting);
            if (waitingSigned == null || TimeUtil.GetTime(-600) > waitingSigned.Value)
                return true;
            return RecoverSignatureTime(incoming) != null && CallLapsesAt(incoming) > CallLapsesAt(waiting);
        }

        /// <summary>From when no producer takes a reserve's CallBack() or Recover(), by its own times: an hour after it was made, or ten minutes after its recovery was signed.</summary>
        internal static long CallLapsesAt(Transaction tx) =>
            Math.Min(tx.Timestamp + Globals.MaxTxAgeSeconds, IsReserveRecover(tx) && RecoverSignatureTime(tx) is { } signed ? signed + 600 : long.MaxValue);

        /// <summary>The most a mempool and a proposal take as the fee of a reserve's CallBack() or Recover(): hundreds of times what a wallet pays for one.</summary>
        internal const decimal MostCallFee = TransactionValidatorService.CallBackRest;

        /// <summary>
        /// Why a mempool and a proposal do not take a reserve's CallBack() or Recover() in its form, or null. They take it as a wallet writes it: within its size
        /// (<see cref="RecoverOverItsSize"/>, <see cref="Utilities.MempoolSizeUtility.MostCallBackChars"/>), with the fields it has and no other, without an amount, and at a fee any reserve that may pay at all can pay.
        /// So each is one that a producer takes at its turn. Another may be void by the time it comes: its contract is made meanwhile, or the reserve has spent what it
        /// takes. Until then it keeps out the good one, which its own waiting leaves no place for. Node-local: a block is judged as before.
        /// </summary>
        internal static string? ReserveCallRefusal(Transaction tx, bool forCache = false)
        {
            if (RecoverOverItsSize(tx) is { } tooLarge) return tooLarge;
            var call = tx == null ? "" : Utilities.MempoolSizeUtility.ReserveCallOf(tx, forCache);
            if (call.Length == 0) return null;
            if (call == "CallBack()" && tx!.Data.Length > Utilities.MempoolSizeUtility.MostCallBackChars)
                return $"A CallBack() carries at most {Utilities.MempoolSizeUtility.MostCallBackChars} characters of data.";
            if (tx!.Fee > MostCallFee) return $"A {call} pays a fee of at most {MostCallFee} VFX.";
            if (tx.Amount != 0M) return $"A {call} carries no amount.";
            var fields = call == "CallBack()" ? FieldsOfACallBack : FieldsOfARecover;
            return ConsensusData.TryRead(tx.Data, out var data, out _) && data is JObject its && its.Descendants().OfType<JProperty>().All(p => fields.Contains(p.Name))
                ? null : $"A {call} names nothing but what a wallet writes in one: {string.Join(", ", fields)}.";
        }

        /// <summary>The names in the Data of the two calls, those inside a Recover()'s <see cref="RecoveryTokens.Field"/> among them. Every one in the history of the main network and of testnet has these alone.</summary>
        private static readonly string[] FieldsOfACallBack = { "Function", "Hash" };
        private static readonly string[] FieldsOfARecover = { "Function", "RecoveryAddress", "RecoverySigScript", "SignatureTime", RecoveryTokens.Field, nameof(RecoveryTokens.Take), nameof(RecoveryTokens.Leave) };

        /// <summary>
        /// The most characters of Data a mempool and a proposal take for a Recover(): its fields as a wallet writes them
        /// (Function, RecoveryAddress, RecoverySigScript of about 185 characters, SignatureTime: about 300 characters, the
        /// largest of them measured 930 bytes as a whole transaction) with room to spare, <see cref="MostRecoverChars"/>, and the
        /// token ids it names (RecoveryTokens, at most 100 of each list), each with its quotes and comma. Node-local: a block is
        /// judged as before.
        /// </summary>
        internal static string? RecoverOverItsSize(Transaction tx)
        {
            if (string.IsNullOrEmpty(tx?.Data) || !IsReserveRecover(tx)) return null;
            var named = 0;
            try
            {
                if (ConsensusData.ParseObjectNoDates(tx.Data)[RecoveryTokens.Field] is JObject tokens)
                    foreach (var list in new[] { "Take", "Leave" })
                        if (tokens[list] is JArray ids)
                            named += ids.Take(RecoveryTokens.MaxNames).Sum(id => Math.Min(RecoveryTokens.MaxIdLength, id.ToString().Length) + 4);
            }
            catch (Exception) { return null; } // one that does not read is refused by its own rules
            var most = MostRecoverChars + named;
            return tx.Data.Length > most ? $"A Recover() carries at most {most} characters of data." : null;
        }

        /// <summary>The characters of a Recover()'s Data besides the token ids it names (<see cref="RecoverOverItsSize"/>).</summary>
        internal const int MostRecoverChars = 4_096;

        /// <summary>A Recover()'s SignatureTime as VerifyTX reads it, null when it has none it can be read as.</summary>
        internal static long? RecoverSignatureTime(Transaction tx)
        {
            if (string.IsNullOrEmpty(tx?.Data)) return null;
            try { return ConsensusData.ParseObjectNoDates(tx.Data)["SignatureTime"]?.ToObject<long?>(); }
            catch (Exception) { return null; }
        }

        /// <summary>
        /// The call a waiting reserve transaction makes, for the checks its reserve's next one is put to: "Recover()" and when it was
        /// signed (<see cref="IsPastRecover"/>), "Register()", or a CallBack() with the payment it names (<see cref="CallBackOf"/>). None for any other function. Read once while it waits,
        /// whatever its Data holds and however many blocks come meanwhile.
        /// </summary>
        internal static readonly Utilities.WaitingKeys WaitingReserveCalls = new(static (tx, _) =>
            tx.TransactionType != TransactionType.RESERVE ? null : ConsensusData.TextOf(tx.Data, "Function") switch
            {
                "Recover()" => new[] { "Recover()", RecoverSignedAt + ConsensusData.TextOf(tx.Data, "SignatureTime") },
                "Register()" => new[] { "Register()" },
                "CallBack()" => new[] { CallBackOf(ConsensusData.TextOf(tx.Data, "Hash")) },
                _ => null,
            });

        /// <summary>A CallBack() of <paramref name="payment"/> as <see cref="WaitingReserveCalls"/> tells it: a payment is found by its hash in any case.</summary>
        internal static string CallBackOf(string? payment) => "CallBack()" + payment?.ToUpperInvariant();

        private const string RecoverSignedAt = "signed at ";

        /// <summary>Whether the waiting transaction with <paramref name="hash"/> is a Recover() that was signed more than ten minutes ago: VerifyTX refuses it from then on.</summary>
        internal static bool IsPastRecover(string? hash, Func<Transaction?> whole) =>
            WaitingReserveCalls.Of(hash, whole).Any(call => call.StartsWith(RecoverSignedAt, StringComparison.Ordinal)
                && long.TryParse(call[RecoverSignedAt.Length..], out var signedAt) && TimeUtil.GetTime(-600) > signedAt);

        public static bool IsReserveRecover(Transaction tx, long? blockHeight = null) =>
            ReadReserveFunction(tx, blockHeight, out var function) && function == "Recover()";

        /// <summary>
        /// Block proposal: keeps transactions in order, dropping one that would overspend together with that sender's
        /// later transactions (so the proposal has no nonce gap). A dropped transaction stays in the mempool for a later
        /// block, where it is re-checked against the new committed balance.
        /// <para>A recovery that names tokens keeps its place: a debit or credit of an entry it names waits for a later block,
        /// whichever comes first, so that what others send to its two addresses does not put the recovery off.</para>
        /// </summary>
        public static List<Transaction> DropSameBlockOverspends(List<Transaction> approved, State? state = null)
        {
            state ??= State.ForPolicy();
            var judgedAt = state.BlockHeight ?? ((Globals.LastBlock?.Height ?? 0) + 1);
            foreach (var tx in approved)
                state.AddLeaving(RecoveryTokens.Leaving(tx, judgedAt));
            var blockedSenders = new HashSet<string>(StringComparer.Ordinal);
            // A reserve with a Recover() among them: the Recover() is taken and the reserve's other transactions wait (a
            // block carries a Recover() as its reserve's only transaction, and the ones taken before it, by nonce, kept it
            // out of every block). They are not valid after it and leave the pool then.
            var recovering = new HashSet<string>(approved.Where(t => IsReserveRecover(t, state.BlockHeight)).Select(t => t.FromAddress ?? ""), StringComparer.Ordinal);
            var result = new List<Transaction>();
            foreach (var tx in approved)
            {
                // Keyed by sender so the proposal has no nonce gap; a private transaction has no sender of its own (CutSender).
                var sender = Privacy.PrivateTransactionTypes.CutSender(tx);
                if (sender != null && blockedSenders.Contains(sender))
                    continue;
                if (sender != null && recovering.Contains(sender) && !IsReserveRecover(tx, state.BlockHeight))
                {
                    Utilities.LogUtility.Log($"[ProcessTxPool] Skipping {tx.Hash} for this block: {sender} has a Recover() in it.", "TransactionData.ProcessTxPool()");
                    continue;
                }
                var (ok, reason) = TryRegister(tx, state);
                if (!ok)
                {
                    if (sender != null) blockedSenders.Add(sender);
                    Utilities.LogUtility.Log($"[ProcessTxPool] Skipping {tx.Hash} for this block: {reason}", "TransactionData.ProcessTxPool()");
                    continue;
                }
                result.Add(tx);
            }
            return result;
        }

        /// <summary>
        /// Mempool admission: would this transaction, added to the same sender's pending transactions, overspend any
        /// holder's balance? (Siblings are taken from the same sender; the proposal and block checks cover the rest.)
        /// </summary>
        public static (bool Ok, string Reason) CheckAgainstPending(Transaction tx, IEnumerable<Transaction> pendingFromSameSender)
        {
            // Each vault's keys, read once for all the sender's pending transactions (VaultKeyCheckReads), not once for each debit.
            using var vaultKeys = VerifiedXCore.Bitcoin.Attestation.VaultKeyCheckReads.Open();
            try { return AgainstPending(tx, pendingFromSameSender, whole: null); }
            catch (OverflowException) { return (false, $"{ReasonPrefix}: {tx?.FromAddress} debits more than a balance can hold."); }
        }

        /// <summary>
        /// The same verdict as <see cref="CheckAgainstPending(Transaction, IEnumerable{Transaction})"/> over the sender's
        /// pending transactions passed without their Data: <paramref name="whole"/> reads one whole (null when it is gone).
        /// A pending transaction is read whole only when its Data is read: to learn its debits when they are read from it
        /// (<see cref="DebitsReadData"/>), unless <paramref name="tx"/> debits VFX alone and the pending one's VFX debit is not
        /// read from its data (only a sale's is); and when it shares a debit with <paramref name="tx"/> and the check that
        /// judges it with <paramref name="tx"/> reads its data (<see cref="JudgingReadsData"/>), or what tells whether it waits
        /// in vain does (<see cref="Data.WaitingInVain.ReadsData"/>). The rest are judged, or
        /// passed over, without it, as they are when read whole. Node-local: the pool's check, so its cost does not grow
        /// with what the sender's other waiting transactions carry.
        /// </summary>
        public static (bool Ok, string Reason) CheckAgainstPending(Transaction tx, IEnumerable<Transaction> pendingWithoutData, Func<Transaction, Transaction?> whole)
        {
            // Each vault's keys, read once for all the sender's pending transactions (VaultKeyCheckReads), not once for each debit.
            using var vaultKeys = VerifiedXCore.Bitcoin.Attestation.VaultKeyCheckReads.Open();
            try { return AgainstPending(tx, pendingWithoutData, whole); }
            catch (OverflowException) { return (false, $"{ReasonPrefix}: {tx?.FromAddress} debits more than a balance can hold."); }
        }

        /// <summary>
        /// Whether <see cref="GetDebits"/> reads a transaction of <paramref name="type"/>'s Data: for any other type its debits
        /// are read from its sender, amount, fee and type alone.
        /// </summary>
        internal static bool DebitsReadData(TransactionType type) =>
            type is TransactionType.VBTC_V2_TRANSFER or TransactionType.VBTC_V2_WITHDRAWAL_REQUEST or TransactionType.VBTC_V2_PAYMENT_BOOKED
                or TransactionType.VBTC_V2_BRIDGE_LOCK or TransactionType.VBTC_V2_SHIELD or TransactionType.NFT_SALE
            || Privacy.PrivateTransactionTypes.IsZkAuthorizedPrivate(type)
            || IsFunctionDispatchType(type);

        /// <summary>
        /// Whether judging a pending transaction of <paramref name="type"/> with another of its sender's (TryRegister, at
        /// admission) reads its Data: its debits (<see cref="DebitsReadData"/>), a reserve's Recover() or Register(), a pool
        /// unlock's credits. For any other type it reads the sender, hash, amount, fee and type alone.
        /// </summary>
        internal static bool JudgingReadsData(TransactionType type) =>
            DebitsReadData(type) || type is TransactionType.RESERVE or TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK;

        private static (bool Ok, string Reason) AgainstPending(Transaction tx, IEnumerable<Transaction> pendingFromSameSender, Func<Transaction, Transaction?>? whole)
        {
            // The waiting sends and this one see the same vault figures as other admissions at this tip.
            using var figures = VerifiedXCore.Bitcoin.Attestation.VaultFigureReads.Open(admission: true);
            var debits = JudgedDebits(tx, blockHeight: null); // admission: judged at the tip + 1
            if (debits.Count == 0)
                return (true, "");
            var state = State.ForPolicy();
            var keys = new HashSet<DebitKey>(debits.Select(d => Canonical(d.Key, state.CanonicalUids)));
            var vfxOnly = keys.All(k => k.Kind == LedgerKind.Native);
            // A reserve's Recover() takes the place of its reserve's other waiting transactions when it enters the pool
            // (MempoolEvictionUtility.GiveWayToRecover): it is judged beside a waiting Recover() of its reserve alone.
            var recovering = IsReserveRecover(tx);
            foreach (var listed in pendingFromSameSender.OrderBy(p => p.Nonce))
            {
                if (listed.Hash == tx.Hash)
                    continue;
                if (recovering && listed.TransactionType != TransactionType.RESERVE)
                    continue;
                bool Shares(List<(DebitKey Key, decimal Amount)> d) => d.Any(x => keys.Contains(Canonical(x.Key, state.CanonicalUids)));
                bool TakesTooMuch(List<(DebitKey Key, decimal Amount)> d) => state.TakesMoreThanHeld(listed.TransactionType, d);
                if (whole == null)
                {
                    if (recovering && (!IsReserveRecover(listed) || ReplacesWaitingRecover(tx, listed)))
                        continue;
                    var read = DataFacts.Of(listed, state.BlockHeight);
                    if (!Shares(read.Debits) || TakesTooMuch(read.Debits) || Data.WaitingInVain.Is(listed, self => self))
                        continue;
                    // A pending transaction that itself no longer fits is left for the proposal to drop. Judged from what was
                    // read, as below: one whose Data does not read still counts with the VFX it takes.
                    TryRegister(listed, state, read);
                    continue;
                }
                // When this one debits VFX alone, the VFX debit is all the two could share, and a pending one's VFX debit is
                // read from its data only for a sale: one that shares nothing is passed over unread.
                if (JudgingReadsData(listed.TransactionType) && vfxOnly && listed.TransactionType != TransactionType.NFT_SALE && !Shares(JudgedDebits(listed, state.BlockHeight)))
                    continue;
                if (FactsOf(listed, state, whole) is not { } facts)
                    continue;
                if (recovering && !facts.IsSweep)
                    continue;
                // A waiting Recover() this one outranks gives way to it at insertion (MempoolEvictionUtility.GiveWayToRecover).
                if (recovering && whole(listed) is { } waitingRecover && ReplacesWaitingRecover(tx, waitingRecover))
                    continue;
                // One that alone takes more than its holder now has, or waits in vain, is refused by every block: it takes nothing from what this one may.
                if (!Shares(facts.Debits) || TakesTooMuch(facts.Debits) || Data.WaitingInVain.Is(listed, whole))
                    continue;
                // A pending transaction that itself no longer fits is left for the proposal to drop.
                TryRegister(listed, state, facts);
            }
            return TryRegister(tx, state);
        }

        /// <summary>
        /// What judging a waiting transaction passed without its Data reads of it, its Data read once while it waits
        /// (<see cref="FactsWhileItWaits"/>) or once for each tip; null when it has left the pool. Of a reserve's calls only a
        /// Recover() and a Register() are judged by their Data.
        /// </summary>
        private static DataFacts? FactsOf(Transaction listed, State state, Func<Transaction, Transaction?> whole)
        {
            if (!JudgingReadsData(listed.TransactionType))
                return DataFacts.Of(listed, state.BlockHeight); // read from what it was passed with
            if (listed.TransactionType == TransactionType.RESERVE && !WaitingReserveCalls.Of(listed.Hash, () => whole(listed)).Any(call => call is "Recover()" or "Register()"))
                return DataFacts.Of(listed, state.BlockHeight);
            if (WaitingFacts.Get(listed.Hash, out var readAt) is { } known)
                return known;
            // One height for the rules it is kept under and those it is read by: a block may be taken back in between.
            var judgedAt = state.BlockHeight ?? ((Globals.LastBlock?.Height ?? 0) + 1);
            var key = (listed.Hash ?? "", ReadingRules.At(judgedAt));
            var keeps = key.Item1.Length > 0 && RestsOnItsDataAlone(listed.TransactionType);
            if (!keeps || !FactsWhileItWaits.TryGet(key, out var facts))
            {
                if (whole(listed) is not { } wholeRow)
                    return null;
                Interlocked.Increment(ref WaitingReadsForTests);
                facts = DataFacts.Of(wholeRow, state.BlockHeight, judgedAt);
                // One that seems to take nothing may be a fault of this node's own: it is read again at the next tip.
                if (keeps && facts.Reads && facts.Debits.Count > 0)
                    FactsWhileItWaits.Set(key, facts);
            }
            WaitingFacts.Put(listed.Hash, facts, readAt);
            return facts;
        }

        /// <summary>
        /// Those of <paramref name="waiting"/> (a sender's transactions in <paramref name="pool"/>, read without their Data) whose
        /// sender still holds what each alone takes (<see cref="State.TakesMoreThanHeld"/>), less those that wait in vain for another
        /// reason (<see cref="Data.WaitingInVain"/>). No block takes the others, so they
        /// neither count against what the sender may still send nor fill a limit on how many of its transactions wait. They stay
        /// in the pool and count again when a deposit covers them. Node-local.
        /// </summary>
        internal static List<TransactionData.WaitingRow> StillCovered(IReadOnlyCollection<TransactionData.WaitingRow> waiting, LiteDB.ILiteCollection<Transaction> pool, State? held = null)
        {
            using var figures = VerifiedXCore.Bitcoin.Attestation.VaultFigureReads.Open(admission: true);
            var state = held ?? State.ForPolicy();
            bool Covered(TransactionData.WaitingRow row)
            {
                Transaction? Whole(Transaction x) => pool.FindById(x.Id);
                var waits = row.WithoutData();
                try { return FactsOf(waits, state, Whole) is { } facts && !state.TakesMoreThanHeld(row.TransactionType, facts.Debits) && !Data.WaitingInVain.Is(waits, Whole); }
                catch (OverflowException) { return false; } // more than any balance can hold
            }
            return waiting.Where(Covered).ToList();
        }
    }
}
