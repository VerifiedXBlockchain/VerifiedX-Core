using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Models.SmartContracts;
using VerifiedXCore.Privacy;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Services
{
    /// <summary>
    /// From Globals.BlockWriteLimitHeight: how much one block makes every node write. A block is limited by what arrives (its
    /// transactions, their text, the contract code they run); this counts what comes of it: the state rows its transactions
    /// write, in units of one small account row, a large row more by its size, which is read, written and hashed whole each time. A
    /// full block of plain payments is exactly <see cref="MaxUnits"/>.
    ///
    /// Counted from the transactions and the state before the block, with what the block's earlier transactions add to the same rows,
    /// so every node counts alike and none reads a clock. The tables hold what was measured: a unit is about the time a plain payment
    /// takes for one of its two rows, checks included. Judged before any signature of the block
    /// (<see cref="LedgerIntegrityRules.OverTransactionCap(ICollection{Transaction}, long)"/>), and a producer fills its block by the
    /// same count (<see cref="Within"/>). Every kind of transaction has its place in <see cref="Types"/> and every contract function in
    /// <see cref="Functions"/>; one without counts for <see cref="Unknown"/>.
    ///
    /// Counted apart, by limits of their own: what a block's start does (a recovery's later parts among it,
    /// StateData.StepRecoveries), the coins its withdrawals are fixed on at its end (BtcWithdrawals.PinCoinReadBudget) and the
    /// delayed payments of reserves that settle after it.
    /// </summary>
    public static class BlockWriteLimit
    {
        /// <summary>The most units a block's transactions count for: a block of 3,000 plain payments, two account rows each.</summary>
        public const int MaxUnits = 6_000;
        /// <summary>A row counts one unit more for each so many bytes of text it holds ...</summary>
        public const int LargeRowBytes = 24_000;
        /// <summary>... and one for each so many entries of its lists (the tokens of an account), each a small document to build.</summary>
        public const int LargeRowEntries = 80;

        /// <summary>What each block moves of all the recoveries still open: half of it for the one that has waited longest, the rest shared evenly between them ...</summary>
        public const int RecoveryUnitsPerBlock = 2_000;
        /// <summary>... but no less than this of each it comes to.</summary>
        public const int LeastRecoveryUnits = 100;
        /// <summary>How many of them a block comes to at most: each takes four look-ups and its own row, however little it has left.</summary>
        public const int RecoveriesPerBlock = 200;

        /// <summary>The units of a contract's row.</summary>
        internal const int ContractRow = 3;
        /// <summary>A vault in a transfer of its vBTC: its contract's row, two holders' entries, and what is read to judge it.</summary>
        internal const int VaultInTransfer = 6;
        /// <summary>A lock drawn on or given back by a bridge transaction: its row, its vault's contract, two holders' entries, the vault's figures.</summary>
        internal const int BridgeLockDrawn = 10;
        /// <summary>A Bitcoin transaction fixed again on a withdrawal's coins: each of up to BtcCanonicalWithdrawal.MaxInputs coins, the vault's figures and the withdrawal.</summary>
        internal const int CoinsFixedAgain = BtcCanonicalWithdrawal.MaxInputs + 10;

        /// <summary>
        /// What a kind of transaction counts for beside its sender's row: <paramref name="Rows"/> small rows,
        /// <paramref name="PerContract"/> units for each contract it names and the size of that contract's row, and
        /// <paramref name="PerEntry"/> for each entry of the lists its Data holds. <paramref name="Grows"/>: it adds its Data to the
        /// row of the contract it names. <paramref name="KeepsData"/>: a row of its own keeps its Data.
        /// </summary>
        internal sealed record Cost(int Rows, int PerContract = 0, int PerEntry = 0, bool Grows = false, bool KeepsData = false);

        /// <summary>A kind of transaction with no place in the tables: dear, so that a new one is not without a limit.</summary>
        internal static readonly Cost Unknown = new(200, PerContract: 10, PerEntry: 10);

        /// <summary>A contract call: by its function (<see cref="Functions"/>); this when it names none the chain knows (it then writes its sender's row alone).</summary>
        private static readonly Cost Call = new(0, PerContract: ContractRow);

        /// <summary>What each kind of transaction counts for.</summary>
        internal static readonly IReadOnlyDictionary<TransactionType, Cost> Types = new Dictionary<TransactionType, Cost>
        {
            [TransactionType.TX] = new(0), // the row it pays: UnitsOf
            [TransactionType.NODE] = new(1),
            [TransactionType.NFT_MINT] = Call, [TransactionType.NFT_TX] = Call, [TransactionType.NFT_BURN] = Call, [TransactionType.NFT_SALE] = Call,
            [TransactionType.SC_MINT] = Call, [TransactionType.SC_TX] = Call, [TransactionType.SC_BURN] = Call,
            [TransactionType.FTKN_MINT] = Call, [TransactionType.FTKN_TX] = Call, [TransactionType.FTKN_BURN] = Call,
            [TransactionType.TKNZ_MINT] = Call, [TransactionType.TKNZ_TX] = Call, [TransactionType.TKNZ_BURN] = Call,
            [TransactionType.TKNZ_WD_ARB] = Call, [TransactionType.TKNZ_WD_OWNER] = Call, [TransactionType.VBTC_V2_CONTRACT_CREATE] = Call,
            [TransactionType.ADNR] = new(2),
            [TransactionType.DSTR] = new(1, KeepsData: true),
            [TransactionType.VOTE_TOPIC] = new(2, KeepsData: true),
            [TransactionType.VOTE] = new(2, KeepsData: true),
            [TransactionType.RESERVE] = new(1), // and what a call-back or a Recover() moves: UnitsOf

            // The validators' own. Registration, sign of life and exit: the bond, the seat and what it signed last.
            [TransactionType.VBTC_V2_VALIDATOR_REGISTER] = new(4),
            [TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT] = new(4),
            [TransactionType.VBTC_V2_VALIDATOR_EXIT] = new(4),
            [TransactionType.VALIDATOR_EVIDENCE] = new(20),
            [TransactionType.FINALITY_VOTES] = new(4, PerEntry: 2), // each vote: its row and its voter's seat
            [TransactionType.VBTC_V2_BURN_ATTESTATION] = new(2),
            [TransactionType.VBTC_V2_BTC_REPORT] = new(10), // and what its events touch: UnitsOf
            [TransactionType.VBTC_V2_BTC_STALLED_REPORT] = new(10),
            [TransactionType.VBTC_V2_BTC_REORG] = new(MaxUnits / 2), // takes back whatever the blocks it replaces had written
            [TransactionType.VBTC_V2_VAULT_REKEY] = new(25),
            [TransactionType.VBTC_V2_PAYMENT_BOOKED] = new(CoinsFixedAgain),

            // Vaults.
            [TransactionType.VBTC_V2_TRANSFER] = new(0, PerContract: VaultInTransfer),
            [TransactionType.VBTC_V2_S3C_VAULT_MOVE] = new(8, PerContract: 1),
            [TransactionType.VBTC_V2_WITHDRAWAL_REQUEST] = new(0, PerContract: 10),
            [TransactionType.VBTC_V2_WITHDRAWAL_COMPLETE] = new(4, PerContract: VaultInTransfer),
            [TransactionType.VBTC_V2_WITHDRAWAL_CANCEL] = new(CoinsFixedAgain, PerContract: VaultInTransfer),
            [TransactionType.VBTC_V2_WITHDRAWAL_VOTE] = new(10, PerContract: 1),
            [TransactionType.VBTC_V2_COIN_PIN] = new(CoinsFixedAgain),
            [TransactionType.VBTC_V2_BRIDGE_EXIT_CONTROL] = new(CoinsFixedAgain),
            [TransactionType.VBTC_V2_BRIDGE_LOCK] = new(4, PerContract: VaultInTransfer),
            [TransactionType.VBTC_V2_BRIDGE_UNLOCK] = new(BridgeLockDrawn),
            [TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK] = new(2, PerEntry: BridgeLockDrawn),
            [TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC] = new(CoinsFixedAgain, PerEntry: BridgeLockDrawn),
            [TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC_COMPLETE] = new(4),
            [TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC_FAIL] = new(4, PerEntry: BridgeLockDrawn),
            [TransactionType.VBTC_V2_BRIDGE_BURN_REFUND] = new(8),

            // Shielded pools: spent and new notes, the tree above them, the pool's row (Globals.MaxPrivateTxPerBlock limits their number).
            [TransactionType.VFX_SHIELD] = new(20), [TransactionType.VFX_UNSHIELD] = new(20), [TransactionType.VFX_PRIVATE_TRANSFER] = new(20),
            [TransactionType.VBTC_V2_SHIELD] = new(20, PerContract: VaultInTransfer), [TransactionType.VBTC_V2_UNSHIELD] = new(20, PerContract: VaultInTransfer),
            [TransactionType.VBTC_V2_PRIVATE_TRANSFER] = new(20, PerContract: VaultInTransfer),
        };

        /// <summary>
        /// What each contract function counts for (StateData.UpdateTreis dispatches a call by its function, whatever its transaction's
        /// type). A token's functions write their caller's row a second time.
        /// </summary>
        internal static readonly IReadOnlyDictionary<string, Cost> Functions = new Dictionary<string, Cost>(StringComparer.Ordinal)
        {
            ["Mint()"] = new(10, PerContract: ContractRow, Grows: true), // its code is read; a vault's deposit script and figures
            ["Update()"] = new(0, PerContract: ContractRow, Grows: true),
            ["Transfer()"] = new(8, PerContract: ContractRow), // its code is read; a vault's two holders' entries
            ["Burn()"] = new(4, PerContract: ContractRow), // and an entry for each holder: UnitsOf
            ["Evolve()"] = new(0, PerContract: ContractRow, Grows: true),
            ["Devolve()"] = new(0, PerContract: ContractRow, Grows: true),
            ["ChangeEvolveStateSpecific()"] = new(0, PerContract: ContractRow, Grows: true),
            ["TokenDeploy()"] = new(10, PerContract: ContractRow, Grows: true),
            ["TokenTransfer()"] = new(0, PerContract: 1), // the token's row is read, not written
            ["TokenMint()"] = new(0, PerContract: ContractRow),
            ["TokenBurn()"] = new(0, PerContract: ContractRow),
            ["TokenPause()"] = new(0, PerContract: ContractRow),
            ["TokenBanAddress()"] = new(0, PerContract: ContractRow, Grows: true),
            ["TokenContractOwnerChange()"] = new(0, PerContract: ContractRow),
            ["TokenVoteTopicCreate()"] = new(0, PerContract: ContractRow, Grows: true),
            ["TokenVoteTopicCast()"] = new(1, PerContract: ContractRow),
            ["TransferCoin()"] = new(0, PerContract: VaultInTransfer),
            ["TransferCoinMulti()"] = new(0, PerContract: VaultInTransfer),
            ["TransferVBTC()"] = new(0, PerContract: VaultInTransfer),
            ["TransferVBTCMulti()"] = new(0, PerContract: VaultInTransfer),
            ["TransferVBTCV2()"] = new(0, PerContract: VaultInTransfer),
            ["TokenizedWithdrawalRequest()"] = new(2, PerContract: ContractRow),
            ["TokenizedWithdrawalComplete()"] = new(2, PerContract: ContractRow),
            ["Sale_Start()"] = new(0, PerContract: ContractRow, Grows: true),
            ["M_Sale_Start()"] = new(0, PerContract: ContractRow, Grows: true),
            ["Sale_Complete()"] = new(2, PerContract: ContractRow, Grows: true), // a vault's two holders' entries; and the rows of each payment in it: UnitsOf
            ["M_Sale_Complete()"] = new(2, PerContract: ContractRow, Grows: true),
            ["Sale_Cancel()"] = new(0, PerContract: ContractRow, Grows: true),
        };

        /// <summary>The functions that write a holder's tokens: their caller's row once more, and the row of whom they pay.</summary>
        private static readonly HashSet<string> TokenFunctions = new(StringComparer.Ordinal) { "TokenDeploy()", "TokenTransfer()", "TokenMint()", "TokenBurn()" };

        /// <summary>
        /// Whether the chain itself makes a transaction: what the validators report, vote and sign, and their own signs of life. Counted, but
        /// never too many: a block with much of it has less room for the others, down to half (<see cref="RoomBeside"/>). Each is
        /// bounded by rules of its own (one report a block, one vote a voter and checkpoint, one sign of life a validator).
        /// </summary>
        internal static bool IsNetworkMade(Transaction tx) => tx.TransactionType is TransactionType.VBTC_V2_BTC_REPORT or TransactionType.VBTC_V2_BTC_REORG
            or TransactionType.VBTC_V2_BTC_STALLED_REPORT or TransactionType.VBTC_V2_VAULT_REKEY or TransactionType.VBTC_V2_PAYMENT_BOOKED
            or TransactionType.VBTC_V2_BURN_ATTESTATION or TransactionType.FINALITY_VOTES or TransactionType.VALIDATOR_EVIDENCE
            or TransactionType.VBTC_V2_VALIDATOR_REGISTER or TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT or TransactionType.VBTC_V2_VALIDATOR_EXIT;

        /// <summary>The units left for everybody's transactions beside what the chain itself makes: half of a block's at least.</summary>
        internal static long RoomBeside(long networkMade) => MaxUnits - Math.Min(networkMade, MaxUnits / 2);

        /// <summary>
        /// Whether a block at <paramref name="height"/> with these transactions makes the nodes write more than a block may. One
        /// transaction alone is never too many: its own rules allow it, and it would otherwise fit no block. Reads no more of the
        /// state than the rows of as many transactions as a block may carry. A row this node cannot read is this node's fault and is
        /// thrown, not answered for.
        /// </summary>
        public static bool Over(IEnumerable<Transaction> transactions, long height)
        {
            if (height < Globals.BlockWriteLimitHeight) return false;
            var rows = new RowSizes(height);
            var (others, networkMade, count) = (0L, 0L, 0);
            foreach (var tx in transactions)
            {
                if (LedgerIntegrityRules.IsCoinbase(tx)) continue; // one small row every block has
                if (IsNetworkMade(tx)) { networkMade += rows.UnitsOf(tx); continue; }
                others += rows.UnitsOf(tx);
                if (++count > 1 && others > MaxUnits) return true;
            }
            return count > 1 && others > RoomBeside(networkMade);
        }

        /// <summary>
        /// What the transactions of one block write, asked in the block's order: the size of each row they touch, read once from the state
        /// before the block, and what those asked before added to it.
        /// </summary>
        internal sealed class RowSizes
        {
            private readonly long _height;
            private readonly Dictionary<string, (long Bytes, long Entries)> _accounts = new(StringComparer.Ordinal);
            private readonly Dictionary<string, (long Bytes, long Entries, long Holders)> _contracts = new(StringComparer.Ordinal);
            public RowSizes(long height) => _height = height;

            /// <summary>The units of <paramref name="tx"/>. Data that cannot be read counts for the least of its kind: its own rules refuse it.</summary>
            public long UnitsOf(Transaction tx)
            {
                var units = SendersRow(tx);
                if (tx.TransactionType == TransactionType.TX) return units + Account(tx.ToAddress);
                var cost = Types.TryGetValue(tx.TransactionType, out var known) ? known : Unknown;
                var root = Read(tx.Data);
                var call = (root is JArray { Count: > 0 } list ? list[0] : root) as JObject;
                var function = Text(call, "Function");
                if (ReferenceEquals(cost, Call) && function != null && Functions.TryGetValue(function, out var its)) cost = its;
                units += cost.Rows;
                if (cost.KeepsData) units += Large(Bytes(tx.Data), 0);
                if (cost.PerEntry > 0 && root is JContainer lists) units += (long)cost.PerEntry * lists.Descendants().Count(t => t.Parent is JArray);
                if (cost.PerContract > 0)
                    foreach (var uid in LedgerIntegrityRules.ReferencedContractUids(tx, anyValue: true))
                    {
                        if (cost.Grows) Grow(uid, Bytes(tx.Data) + TopicFields);
                        units += cost.PerContract + ContractSize(uid);
                        if (function == "Burn()") units += _contracts[uid].Holders;
                    }
                if (function != null && TokenFunctions.Contains(function) && ReferenceEquals(known, Call)) units += TokenRows(tx, function, call);
                if (function is "Sale_Complete()" or "M_Sale_Complete()" && ReferenceEquals(known, Call)) units += SalePayments(tx, call);
                if (tx.TransactionType == TransactionType.RESERVE) units += ReserveCall(tx, function, call);
                if (tx.TransactionType == TransactionType.VBTC_V2_BTC_REPORT) units += Report(root as JObject);
                return units;
            }

            /// <summary>A topic's stored fields beside the text its transaction carries.</summary>
            private const int TopicFields = 400;
            /// <summary>What a recovery counts a waiting payment it takes back for: the payment's row and those of its reserve, the recovery address and the payee; or its contract, or vault, and what it holds of it.</summary>
            internal long OfWaiting(ReserveTransactions row, string recovery)
            {
                if (row.TransactionType == TransactionType.TX) return 1 + Account(row.FromAddress) + Account(recovery) + Account(row.ToAddress);
                return 1 + VaultInTransfer + WaitingContract(row);
            }

            // Settlement already includes the two small account writes in the price of a payment.
            internal long OfSettlement(ReserveTransactions row) => row.TransactionType == TransactionType.TX
                ? 1 + (Account(row.FromAddress) - 1) + (Account(row.ToAddress) - 1)
                : ReserveSettlement.WithFigure + WaitingContract(row);

            private long WaitingContract(ReserveTransactions row)
            {
                var uid = row.TransactionType == TransactionType.VBTC_V2_TRANSFER ? Text(Read(row.Data) as JObject, "ContractUID") : LedgerIntegrityRules.DispatchedCall(row.Data).ContractUID;
                return Large(Bytes(row.Data), 0) + (string.IsNullOrEmpty(uid) ? 0 : ContractSize(uid));
            }

            /// <summary>What a token new to an account adds to its row: its id, name and ticker at their longest (LedgerIntegrityRules.MaxTokenNameLength).</summary>
            private const int TokenEntryBytes = 200;

            /// <summary>The sender's account row; and for one sent from a reserve the row that keeps it, Data and all, until it settles.</summary>
            private long SendersRow(Transaction tx)
            {
                if (PrivateTransactionTypes.IsZkAuthorizedPrivate(tx.TransactionType) || BtcAttestTx.IsAttestationType(tx.TransactionType)) return 0;
                var units = Account(tx.FromAddress);
                if (tx.TransactionType != TransactionType.RESERVE && tx.FromAddress?.StartsWith("xRBX") == true) units += 1 + Large(Bytes(tx.Data), 0);
                return units;
            }

            private long TokenRows(Transaction tx, string function, JObject? call)
            {
                if (function == "TokenTransfer()") return Account(tx.FromAddress) + Account(Text(call, "ToAddress") ?? tx.ToAddress, newToken: true);
                return Account(tx.FromAddress, newToken: function != "TokenBurn()");
            }

            /// <summary>
            /// Each payment a completed sale carries (to the seller, and to whom its royalty goes): the row of whom it pays, by whichever
            /// spelling of the field the apply takes it from, and the buyer's once more.
            /// </summary>
            private long SalePayments(Transaction tx, JObject? call) => (call?["Transactions"] as JArray)?.OfType<JObject>().Sum(payment =>
                Account(tx.FromAddress) + payment.Properties().Where(p => p.Name.Equals("ToAddress", StringComparison.OrdinalIgnoreCase)).Sum(p => Account((p.Value as JValue)?.Value as string))) ?? 0;

            /// <summary>
            /// A Recover() moves the balances: the reserve's row once more, and the recovery address's, which takes the reserve's tokens
            /// into it. All else it moves from the next block on, by a limit of its own. A call-back settles the row it names: its
            /// accounts, or its contract.
            /// </summary>
            private long ReserveCall(Transaction tx, string? function, JObject? call)
            {
                if (function == "Recover()")
                {
                    var to = StateData.GetSpecificAccountStateTrei(tx.FromAddress)?.RecoveryAccount;
                    return 2 * Account(tx.FromAddress) + (to == null ? 1 : WithTokensOf(tx.FromAddress!, to));
                }
                if (function != "CallBack()") return 0;
                var hash = Text(call, "Hash");
                if (string.IsNullOrEmpty(hash) || Bytes(hash) >= LongestKey || ReserveTransactions.GetTransactionsForApply(hash) is not { } row) return 0;
                if (row.TransactionType == TransactionType.TX) return Account(row.FromAddress) + Account(row.ToAddress);
                var uid = StateData.ReserveRowCall(row.Data).ContractUID;
                return VaultInTransfer + (string.IsNullOrEmpty(uid) ? 0 : ContractSize(uid));
            }

            /// <summary>
            /// A Bitcoin report's rows: each header, and for each transaction it shows the coins it spends and those it may make. A
            /// transaction names an output in 31 bytes at least and an input in 41, and each is one coin's row and its vault's figures.
            /// </summary>
            private static long Report(JObject? report)
            {
                long units = (report?["Headers"] as JArray)?.Count ?? 0;
                foreach (var shown in (report?["Events"] as JArray ?? new JArray()).Select(e => e as JObject))
                    units += 4 + 2 * ((shown?["Spends"] as JArray)?.Count ?? 0) + 2 * ((shown?["TxHex"] as JValue)?.Value is string hex ? hex.Length / (2 * LeastOutputBytes) : 0);
                return units;
            }
            private const int LeastOutputBytes = 31;

            private long Account(string? address, bool newToken = false)
            {
                if (address == null) return 1;
                if (!_accounts.TryGetValue(address, out var size))
                {
                    var tokens = StateData.GetSpecificAccountStateTrei(address)?.TokenAccounts;
                    size = tokens is { Count: > 0 } ? (LedgerIntegrityRules.TokenAccountsText(tokens), tokens.Count) : (0, 0);
                }
                _accounts[address] = newToken ? size = (size.Bytes + TokenEntryBytes, size.Entries + 1) : size;
                return 1 + Large(size.Bytes, size.Entries);
            }

            /// <summary>
            /// The row of an address once it has the tokens of another too, up to what an account may hold. Each number only grows by what comes
            /// before, up to its own most: with a transaction left out, those after it never count for more (<see cref="Within"/>).
            /// </summary>
            private long WithTokensOf(string from, string to)
            {
                Account(from); Account(to);
                static long Most(long held, long more, long most) => Math.Max(held, Math.Min(held + more, most));
                var (held, more) = (_accounts[to], _accounts[from]);
                _accounts[to] = (Most(held.Bytes, more.Bytes, LedgerIntegrityRules.MaxTokenAccountTextChars), Most(held.Entries, more.Entries, LedgerIntegrityRules.MaxTokenAccounts));
                return Account(to);
            }

            private void Grow(string uid, long bytes)
            {
                var size = Contract(uid);
                _contracts[uid] = (size.Bytes + bytes, size.Entries, size.Holders);
            }

            private long ContractSize(string uid) => Large(Contract(uid).Bytes, Contract(uid).Entries);

            private (long Bytes, long Entries, long Holders) Contract(string uid)
            {
                if (_contracts.TryGetValue(uid, out var size)) return size;
                var state = Bytes(uid) >= LongestKey ? null : NodeStateFaultException.OnRead("a contract row", () => SmartContractStateTrei.GetSmartContractState(uid));
                return _contracts[uid] = state == null ? (0, 0, 0) : (BytesOf(state), EntriesOf(state), state.LedgerHolders ?? 0);
            }

            /// <summary>The database refuses a look-up by a longer key; no row has one.</summary>
            private const int LongestKey = 1023;
        }

        /// <summary>The units a row counts for its size, beside what a small one does.</summary>
        internal static long Large(long bytes, long entries) => bytes / LargeRowBytes + entries / LargeRowEntries;

        /// <summary>The bytes of the texts a contract's row holds, by its fields: the same on every node, however its store keeps them.</summary>
        internal static long BytesOf(SmartContractStateTrei contract)
        {
            static long Each(IEnumerable<string?>? texts) => texts?.Sum(t => Bytes(t) + 16) ?? 0;
            var token = contract.TokenDetails;
            return Bytes(contract.ContractData) + Bytes(contract.Locators) + Bytes(contract.MD5List) + Each(contract.PurchaseKeys) + Each(contract.CancelledSaleBuyers)
                + Bytes(token?.TokenName) + Bytes(token?.TokenTicker) + Each(token?.AddressBlackList)
                + (token?.TokenTopicList?.Sum(t => t == null ? 0 : Bytes(t.TopicUID) + Bytes(t.TopicName) + Bytes(t.TopicDescription) + 400) ?? 0);
        }

        private static long EntriesOf(SmartContractStateTrei contract) => (contract.TokenDetails?.TokenTopicList?.Count ?? 0) + (contract.PurchaseKeys?.Count ?? 0);

        /// <summary>What a recovery counts a contract for that it hands over.</summary>
        internal static long UnitsOfHandingOver(SmartContractStateTrei contract) => (contract.LedgerHolders > 0 ? VaultInTransfer : ContractRow) + Large(BytesOf(contract), EntriesOf(contract));

        internal static long Bytes(string? text) => string.IsNullOrEmpty(text) ? 0 : Encoding.UTF8.GetByteCount(text);

        /// <summary>Data as the functions that apply it find it, whichever reader is in force: its first value, no date made of a text. Null when it does not read.</summary>
        internal static JToken? Read(string? data)
        {
            if (string.IsNullOrWhiteSpace(data)) return null;
            try
            {
                using var reader = new JsonTextReader(new StringReader(data)) { DateParseHandling = DateParseHandling.None };
                while (reader.Read())
                    if (reader.TokenType != JsonToken.Comment)
                        return JToken.ReadFrom(reader);
                return null;
            }
            catch (Exception ex) when (!StateData.IsNodeLocalFault(ex)) { return null; }
        }

        private static string? Text(JObject? of, string field) => Convert.ToString((of?[field] as JValue)?.Value, System.Globalization.CultureInfo.InvariantCulture) is { Length: > 0 } text ? text : null;

        // ── What a producer takes ────────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// The parts of a block's room that are kept while there is something for them, a quarter each: for what reserves' owners
        /// recover or call back, for what the bridge pays out, and for withdrawals. What they leave, the others take, a half of it kept for
        /// payments and other small calls, or a few dear calls would leave them no room; and what those leave, they.
        /// </summary>
        internal enum Share { Recovery, Bridge, Withdrawal, Small, Other }

        /// <summary>The most text a small call carries: a transfer of a token or of one vault's vBTC does, one over many vaults or of contract code does not.</summary>
        internal const int SmallCall = 500;
        /// <summary>... and the most units it counts for: a contract's Transfer() does. A payment to an account of many tokens counts for more, and is told by its units when its turn comes (<see cref="Take"/>).</summary>
        internal const int UnitsOfASmallCall = 12;

        internal static Share ShareOf(Transaction tx) =>
            MempoolSizeUtility.ReserveCallOf(tx).Length > 0 ? Share.Recovery
            : MempoolSizeUtility.IsCasterBridgeTransaction(tx) ? Share.Bridge
            : tx.TransactionType is TransactionType.VBTC_V2_WITHDRAWAL_REQUEST or TransactionType.VBTC_V2_WITHDRAWAL_COMPLETE or TransactionType.VBTC_V2_WITHDRAWAL_CANCEL
                or TransactionType.VBTC_V2_WITHDRAWAL_VOTE or TransactionType.VBTC_V2_COIN_PIN or TransactionType.VBTC_V2_BRIDGE_EXIT_CONTROL ? Share.Withdrawal
            : (tx.Data?.Length ?? 0) <= SmallCall ? Share.Small
            : Share.Other;

        /// <summary>Known to this process alone: drawn with it, whose turn it is in a block built here is nobody's to foresee or to arrange.</summary>
        private static readonly string Drawn = Guid.NewGuid().ToString("N");

        /// <summary>How many that do not fit in what is left are passed over for a smaller one before a part of the block counts as full.</summary>
        private const int MostPassedOver = 50;

        /// <summary>The units a producer keeps for reserves' calls in every block, whatever else it has: a quarter of what the chain itself leaves at least (<see cref="RoomBeside"/>).</summary>
        internal const int KeptForReserveCalls = MaxUnits / 2 / 4;
        /// <summary>The most units a Recover() counts for: four times the row of an account with all the tokens one may hold, and its own.</summary>
        internal static readonly long MostOfARecover = 5 + 4 * Large(LedgerIntegrityRules.MaxTokenAccountTextChars, LedgerIntegrityRules.MaxTokenAccounts);
        /// <summary>The most units a CallBack() counts for: a contract's row of 15 MB, about what the database keeps in one.</summary>
        internal const int MostOfACallBack = 650;

        /// <summary>
        /// What a producer takes of <paramref name="chosen"/> (each sender's in nonce order) for a block at
        /// <paramref name="height"/>, in the order given: all that <see cref="Over"/> allows. What the chain itself makes first; of the
        /// rest by the kept shares (<see cref="Share"/>), and in each one of every sender's in turn, the senders in an order drawn for
        /// the height. A sender with a transaction left out has its later ones left out too, so none is left with a gap. What is
        /// left out stays in the pool.
        /// </summary>
        public static List<Transaction> Within(List<Transaction> chosen, long height)
        {
            if (height < Globals.BlockWriteLimitHeight) return chosen;
            // Counted in the block's order with all of them there: with some left out none of the others counts for more.
            var rows = new RowSizes(height);
            var units = new Dictionary<Transaction, long>(ReferenceEqualityComparer.Instance);
            var (all, networkMade) = (0L, 0L);
            foreach (var tx in chosen)
            {
                units[tx] = rows.UnitsOf(tx);
                if (IsNetworkMade(tx)) networkMade += units[tx]; else all += units[tx];
            }
            return all <= RoomBeside(networkMade) ? chosen : Take(chosen, height, tx => units[tx], RoomBeside(networkMade));
        }

        /// <summary>
        /// A whole pool cut to what a block may carry, in the pool's order, by the same shares and turns as <see cref="Within"/>: what
        /// a producer would leave out takes none of the block's space from the rest (MempoolSizeUtility.SizeMempoolDown). Only what
        /// a turn comes to is counted, whatever the pool holds.
        /// </summary>
        public static List<Transaction> WithinPool(List<Transaction> pool, long height)
        {
            if (height < Globals.BlockWriteLimitHeight || pool.Count < 2) return pool;
            var rows = new RowSizes(height);
            var units = new Dictionary<Transaction, long>(ReferenceEqualityComparer.Instance);
            long UnitsOf(Transaction tx) => units.TryGetValue(tx, out var known) ? known : units[tx] = rows.UnitsOf(tx);
            // A block takes one report of the Bitcoin chain, however many wait.
            static bool IsReport(Transaction tx) => tx.TransactionType is TransactionType.VBTC_V2_BTC_REPORT or TransactionType.VBTC_V2_BTC_REORG or TransactionType.VBTC_V2_BTC_STALLED_REPORT;
            var room = RoomBeside(pool.Where(t => IsNetworkMade(t) && !IsReport(t)).Sum(UnitsOf) + pool.Where(IsReport).Select(UnitsOf).DefaultIfEmpty().Max());
            var kept = new HashSet<Transaction>(Take(pool.OrderBy(t => t.Nonce).ToList(), height, UnitsOf, room), ReferenceEqualityComparer.Instance);
            return kept.Count == pool.Count ? pool : pool.Where(kept.Contains).ToList();
        }

        private static readonly Share[] Kept = { Share.Recovery, Share.Bridge, Share.Withdrawal };

        private static List<Transaction> Take(List<Transaction> given, long height, Func<Transaction, long> unitsOf, long room)
        {
            var waiting = InTurn(given, height);
            var taken = new HashSet<Transaction>(given.Where(IsNetworkMade), ReferenceEqualityComparer.Instance);
            var before = taken.Count;
            var next = new Dictionary<string, int>(StringComparer.Ordinal); // how many of a sender's are taken: only the one after them can be
            var left = room;
            var aside = new List<(Transaction Tx, string Sender, int Place, int At)>();

            // Up to `most` units of a share's, in turn, and its first one even past that where the block has the room: one of
            // more units than its share would wait for good.
            void TakeOf(Share share, long most, bool smallOnly = false)
            {
                var (spent, passedOver) = (0L, 0);
                foreach (var (tx, sender, place, at) in waiting[(int)share])
                {
                    if (next.GetValueOrDefault(sender) != place) continue;
                    var units = unitsOf(tx);
                    if (smallOnly && units > UnitsOfASmallCall) { aside.Add((tx, sender, place, at)); continue; }
                    if (units <= left && (spent + units <= most || spent == 0))
                    {
                        taken.Add(tx);
                        next[sender] = place + 1;
                        (spent, left) = (spent + units, left - units);
                    }
                    else if (++passedOver > MostPassedOver) break;
                }
            }
            foreach (var kept in Kept) TakeOf(kept, room / 4);
            TakeOf(Share.Small, left / 2, smallOnly: true);
            waiting[(int)Share.Other] = waiting[(int)Share.Other].Concat(aside).OrderBy(w => w.At).ToList(); // short, but dear: in turn with the dear ones
            TakeOf(Share.Other, left);
            TakeOf(Share.Small, left);
            foreach (var kept in Kept) TakeOf(kept, left);
            // None fits: the first is over the limit by itself, and one alone is never too many.
            if (taken.Count == before && waiting.SelectMany(w => w).Where(w => w.Place == 0).Select(w => w.Tx).FirstOrDefault() is { } alone) taken.Add(alone);
            return WithoutTheRest(given, taken);
        }

        /// <summary>
        /// Each share's transactions in the order they are taken: one of every sender's after the other, the senders in an order drawn
        /// for the height, a sender's own in nonce order, each with its place among them and where it is in the order of all. A few that a sender sent before one
        /// of an earlier share, or before a sign of life, go with it (<see cref="BlockWithdrawalCap.GoAlong"/>); one with more before
        /// it waits with them. None goes with a reserve's call: a block without that call shows whether it had room by the calls it has (ReserveCallsLeftOut.TakenUp).
        /// </summary>
        private static List<(Transaction Tx, string Sender, int Place, int At)>[] InTurn(List<Transaction> given, long height)
        {
            var inTurn = new List<(Transaction Tx, string Sender, Share Share, int Place, string Turn)>(given.Count);
            foreach (var own in given.GroupBy(t => SenderOf(t) ?? "\u001f" + t.Hash, StringComparer.Ordinal))
            {
                var sent = own.ToList();
                var shares = sent.Select(t => IsNetworkMade(t) ? Share.Bridge : ShareOf(t)).ToArray();
                var with = (Share[])shares.Clone();
                foreach (var share in Kept.Reverse()) // the earlier share last: it is the one kept
                {
                    var (others, last) = (0, -1);
                    for (var i = 0; i < shares.Length && others <= BlockWithdrawalCap.GoAlong; i++)
                        if (shares[i] > share) others++; else last = i;
                    for (var i = 0; i <= last; i++) if (with[i] > share) with[i] = share;
                }
                var turn = BtcWithdrawals.TurnOf($"{Drawn}|{height}|{own.Key}");
                var place = 0;
                for (var i = 0; i < sent.Count; i++)
                {
                    if (i > 0 && with[i] < with[i - 1]) with[i] = with[i - 1];
                    if (!IsNetworkMade(sent[i])) inTurn.Add((sent[i], own.Key, with[i], place++, turn));
                }
            }
            // Of the reserves' calls at a place a Recover() and a CallBack() by turns, and first the one at every other height: however many wait of the one kind, and
            // however dear they are, they hold up none of the other.
            var ordered = inTurn.GroupBy(t => (t.Place, Call: MempoolSizeUtility.ReserveCallOf(t.Tx)))
                .SelectMany(kind => kind.OrderBy(t => t.Turn, StringComparer.Ordinal).Select((t, nth) => (Of: t, Nth: nth, Later: kind.Key.Call == (height % 2 == 0 ? "Recover()" : "CallBack()"))))
                .OrderBy(t => t.Of.Place).ThenBy(t => t.Nth).ThenBy(t => t.Later).Select((t, at) => (t.Of.Tx, t.Of.Sender, t.Of.Place, At: at, t.Of.Share)).ToList();
            return Enum.GetValues<Share>().Select(share => ordered.Where(t => t.Share == share).Select(t => (t.Tx, t.Sender, t.Place, t.At)).ToList()).ToArray();
        }

        /// <summary>
        /// Whose turn a transaction takes, and whose later ones wait for it: its sender's. A reserve's Recover() and its CallBack()s have a turn of their own each: what
        /// its key sent before them, whoever has that, would hold them back (MempoolSizeUtility.BlockCut offers them in that order too).
        /// </summary>
        private static string? SenderOf(Transaction tx) => MempoolSizeUtility.ReserveCallOf(tx) is { Length: > 0 } call ? call + tx.FromAddress : LedgerIntegrityRules.ProposalCutSender(tx);

        /// <summary><paramref name="given"/> without those that were not <paramref name="taken"/>, nor what their senders sent after them.</summary>
        private static List<Transaction> WithoutTheRest(List<Transaction> given, HashSet<Transaction> taken)
        {
            var gapIn = new HashSet<string>(StringComparer.Ordinal);
            var kept = new List<Transaction>(given.Count);
            foreach (var tx in given)
            {
                var sender = SenderOf(tx);
                if (sender != null && gapIn.Contains(sender)) continue;
                if (taken.Contains(tx)) kept.Add(tx);
                else if (sender != null) gapIn.Add(sender);
            }
            return kept;
        }
    }
}
