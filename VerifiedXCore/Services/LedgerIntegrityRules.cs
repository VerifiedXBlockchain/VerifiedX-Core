using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Models;
using VerifiedXCore.Models.SmartContracts;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Services
{
    /// <summary>
    /// Security audit Sep 2026 — independent-review follow-ups (same class as VX-01/VX-02: ledger rows written for an
    /// address or amount the signer does not control). Stateless consensus predicates, shared by
    /// TransactionValidatorService and the AuditReplayScanService so the scan certifies exactly the enforced rules.
    /// Each returns null when the transaction satisfies the rule, else the rejection reason.
    /// </summary>
    public static class LedgerIntegrityRules
    {
        // ── NEW-04: fungible-token functions debit the address named in the data, so it must be the signer ──────

        public const string LegacyTokenTransferToAddress = "Token_Base";

        public static string? TokenTransfer(string txFrom, string txTo, string? dataFrom, string? dataTo, decimal? amount, long? height = null)
        {
            if (dataFrom != txFrom) return "Token transfer FromAddress must be the transaction signer.";
            // From the path-audit rules the older shape is refused: to a recipient with no account yet, the apply credited
            // the tokens to an account keyed "Token_Base", and the recipient never had them (fifth review, round 30).
            if (height != null && height.Value >= Globals.PathAuditRulesHeight && string.Equals(txTo, LegacyTokenTransferToAddress, StringComparison.OrdinalIgnoreCase))
                return "A token transfer is addressed to its recipient (ToAddress), not to Token_Base.";
            // Older wallets addressed token transfers to "Token_Base" with the recipient only in the data; that shape is in
            // the chain history (found by the replay scan: 193 testnet transactions) and must keep replaying. The holder
            // signs the data, so the data recipient is authorised either way; the binding is a consistency rule.
            if (dataTo != txTo && txTo != LegacyTokenTransferToAddress) return "Token transfer ToAddress must be the transaction's ToAddress.";
            if (amount == null || amount.Value <= 0M) return "Token transfer amount must be greater than zero.";
            // NEW-09: the apply loads the sender and recipient accounts as two copies and saves the recipient's (stale,
            // pre-debit) copy last, so a transfer to oneself added the amount without the debit - a mint per transaction.
            if (dataTo == dataFrom) return "Token transfer to the sender's own address is refused.";
            return null;
        }

        /// <summary>
        /// NEW-09 (follow-up): the apply resolves both addresses through LiteDB's collation (case and invisible characters
        /// ignored), so a recipient that merely LOOKS different ("XABC…", "xa­bc…") still loads the sender's own account
        /// twice. Refused when the data recipient resolves to the sender's account.
        /// </summary>
        public static string? TokenTransferResolvesToSender(string? dataFrom, string? dataTo)
        {
            if (string.IsNullOrEmpty(dataFrom) || string.IsNullOrEmpty(dataTo)) return null;
            var toAccount = VerifiedXCore.Data.StateData.GetSpecificAccountStateTrei(dataTo);
            if (toAccount == null) return null;
            // Compare the two RESOLVED records (fifth review): a sender whose record was itself created under an alias
            // key (e.g. "xa­bc..." via an unvalidated payment recipient) resolves to a record whose Key differs from
            // its address text, yet sender and recipient still load that one record twice.
            var fromAccount = VerifiedXCore.Data.StateData.GetSpecificAccountStateTrei(dataFrom);
            var same = string.Equals(toAccount.Key, dataFrom, StringComparison.Ordinal)
                || (fromAccount != null && string.Equals(fromAccount.Key, toAccount.Key, StringComparison.Ordinal));
            return same ? "Token transfer recipient resolves to the sender's own account." : null;
        }

        public static string? TokenBurn(string txFrom, string? dataFrom, decimal? amount)
        {
            if (dataFrom != txFrom) return "Token burn FromAddress must be the transaction signer.";
            if (amount == null || amount.Value <= 0M) return "Token burn amount must be greater than zero.";
            return null;
        }

        public static string? TokenVoteCast(string txFrom, string? dataFrom) =>
            dataFrom != txFrom ? "Token vote FromAddress must be the transaction signer." : null;

        // ── NEW-05: legacy V1 vBTC (tokenization) transfers ────────────────────────────────────────────────────

        public static string? V1TransferAmount(decimal? amount) =>
            VBTCService.GetVbtcAmountError(amount, "legacy vBTC (V1) transfer");

        /// <summary>
        /// Each co-signed input must carry its holder's valid signature over SignatureInput + tx.ToAddress +
        /// tx.FromAddress (it was computed and ignored, so any holder's balance could be spent) and a positive amount.
        /// </summary>
        public static string? V1TransferMultiInput(VBTCTransferInput input, string signatureInput, string txTo, string txFrom)
        {
            if (input?.FromAddress == null || input.Signature == null) return "Missing signature/from address in inputs.";
            var amountError = VBTCService.GetVbtcAmountError(input.Amount, "legacy vBTC (V1) transfer input");
            if (amountError != null) return amountError;
            bool ok;
            try { ok = SignatureService.VerifySignature(input.FromAddress, signatureInput + txTo + txFrom, input.Signature); }
            catch { ok = false; }
            return ok ? null : $"Input signature for {input.FromAddress} is not valid.";
        }

        // ── NEW-06: one contract creation per ContractUID per block ─────────────────────────────────────────────

        /// <summary>
        /// The ContractUID a transaction creates (Mint(), TokenDeploy(), vBTC V2 contract create), or null. The
        /// "already deployed" checks read committed state only, so two creations of one UID in the same block both
        /// passed and the second credited its own supply under the first's contract. From Globals.TypeDefinedFieldsHeight
        /// only a transaction of a type whose Data state application runs as a contract call (<see cref="ContractFunctionTypes"/>)
        /// creates anything: the same fields in another type's Data create nothing and are not read as a creation.
        /// </summary>
        public static string? CreatedContractUid(Transaction tx, long height)
        {
            if (tx?.Data == null) return null;
            if (height >= Globals.TypeDefinedFieldsHeight && !ContractFunctionTypes.Contains(tx.TransactionType)) return null;
            return CreationNamedInText(tx);
        }

        /// <summary>The contract <paramref name="tx"/>'s Data names as created, read from its text whatever the height (<see cref="CreatedContractUid"/> applies the height).</summary>
        internal static string? CreationNamedInText(Transaction tx)
        {
            if (tx?.Data == null) return null;
            try
            {
                var (_, _, uid, function, _) = TransactionUtility.GetSCTXFunctionAndUID(tx);
                if (tx.TransactionType == TransactionType.VBTC_V2_CONTRACT_CREATE || function == "Mint()" || function == "TokenDeploy()")
                    return string.IsNullOrEmpty(uid) ? null : uid;
            }
            catch (Exception ex) when (!VerifiedXCore.Data.StateData.IsOutOfMemory(ex)) { } // that one is this node's own, and the answer is kept
            return null;
        }

        // ── The rules read the contract call the dispatcher runs ────────────────────────────────────────────────

        /// <summary>The transaction types whose Data is a contract call that validation and state application dispatch on.</summary>
        public static readonly TransactionType[] ContractCallTypes =
        {
            TransactionType.NFT_TX, TransactionType.NFT_MINT, TransactionType.NFT_BURN, TransactionType.NFT_SALE,
            TransactionType.FTKN_MINT, TransactionType.FTKN_TX, TransactionType.FTKN_BURN,
            TransactionType.TKNZ_MINT, TransactionType.TKNZ_TX, TransactionType.TKNZ_BURN,
            TransactionType.SC_MINT, TransactionType.SC_TX, TransactionType.SC_BURN,
            TransactionType.VBTC_V2_CONTRACT_CREATE, TransactionType.TKNZ_WD_ARB, TransactionType.TKNZ_WD_OWNER,
        };

        /// <summary>The function and contract a contract call names, read exactly as the dispatchers read them (VerifyTX and StateData.UpdateTreis).</summary>
        public static (string? Function, string? ContractUID) DispatchedCall(string? txData)
        {
            if (string.IsNullOrEmpty(txData)) return (null, null);
            // Step for step as the dispatchers do it: the function is kept even when reading the contract's UID then
            // fails (the dispatcher runs it with no UID), and the single-object shape is tried only when the array
            // shape gave nothing at all.
            string? function = null, uid = null;
            var read = false;
            try
            {
                var first = TextReads.DeserializeArray(txData)![0];
                function = (string?)first["Function"];
                uid = (string?)first["ContractUID"];
                read = true;
            }
            catch (Exception ex) when (!VerifiedXCore.Data.StateData.IsOutOfMemory(ex)) { }
            try
            {
                if (!read)
                {
                    var obj = TextReads.ObjectParse(txData);
                    uid = obj["ContractUID"]?.ToObject<string?>();
                    function = obj["Function"]?.ToObject<string?>();
                }
            }
            catch (Exception ex) when (!VerifiedXCore.Data.StateData.IsOutOfMemory(ex)) { }
            return (function, uid);
        }

        /// <summary>
        /// The call a transaction at <paramref name="height"/> names. Below Globals.StrictDataReaderHeight exactly
        /// <see cref="DispatchedCall(string?)"/>; from it the same steps over Data read once by
        /// <see cref="ConsensusData"/>, which validation and state application both dispatch on: Data the strict reader
        /// refuses names no call.
        /// </summary>
        public static (string? Function, string? ContractUID) DispatchedCall(string? txData, long height)
        {
            if (!ConsensusData.IsStrict(height))
                return DispatchedCall(txData);
            if (string.IsNullOrEmpty(txData) || !ConsensusData.TryRead(txData, out var root, out _))
                return (null, null);
            return CallOf(root);
        }

        /// <summary>
        /// The call in Data the strict reader read (<see cref="ConsensusData.TryRead"/>): the first element of an array, or
        /// the object itself, read in the steps <see cref="DispatchedCall(string?)"/> takes. (null, null) for a null root.
        /// </summary>
        public static (string? Function, string? ContractUID) CallOf(JToken? root)
        {
            string? function = null, uid = null;
            try
            {
                if (root is JArray array)
                {
                    // As the array shape is read below the height: the function is kept when the UID cannot be read.
                    var first = array[0];
                    function = (string?)first["Function"];
                    uid = (string?)first["ContractUID"];
                }
                else if (root is JObject obj)
                {
                    uid = obj["ContractUID"]?.ToObject<string?>();
                    function = obj["Function"]?.ToObject<string?>();
                }
            }
            catch (Exception ex) when (!VerifiedXCore.Data.StateData.IsOutOfMemory(ex)) { }
            return (function, uid);
        }

        /// <summary>Whether Data starts or ends with a character <see cref="string.Trim()"/> removes (what a trimming store drops).</summary>
        public static bool DataHasEdgeWhitespace(string? data) =>
            !string.IsNullOrEmpty(data) && (char.IsWhiteSpace(data[0]) || char.IsWhiteSpace(data[^1]));

        /// <summary>
        /// Whether a transaction's Data, read as JSON, carries a comment. The rules here read Data with JToken.Parse,
        /// which returns a leading comment as the root, while the code that runs a call skips it: such Data reads as no
        /// call to the rules and as a call to the dispatcher. No wallet writes a comment. Data that is not JSON is left
        /// to the other rules. Reads the text once, never throws.
        /// </summary>
        public static bool DataHasJsonComment(string? data)
        {
            if (string.IsNullOrEmpty(data) || (data.IndexOf("/*", StringComparison.Ordinal) < 0 && data.IndexOf("//", StringComparison.Ordinal) < 0))
                return false;
            try
            {
                using var reader = new Newtonsoft.Json.JsonTextReader(new System.IO.StringReader(data)) { SupportMultipleContent = true, MaxDepth = null };
                while (reader.Read())
                    if (reader.TokenType == Newtonsoft.Json.JsonToken.Comment)
                        return true;
            }
            catch (Exception ex) { VerifiedXCore.Data.StateData.IsOutOfMemory(ex); } // not JSON past this point
            return false;
        }

        /// <summary>The first element of a contract call (array shape) or the call itself (object shape); null when it is neither.</summary>
        private static JObject? CallObject(string txData, long height)
        {
            try
            {
                var root = ConsensusData.IsStrict(height) ? ConsensusData.Read(txData) : TextReads.TokenParse(txData);
                return root is JArray arr ? (arr.Count > 0 ? arr[0] as JObject : null) : root as JObject;
            }
            catch (Exception ex) { VerifiedXCore.Data.StateData.IsOutOfMemory(ex); return null; }
        }

        /// <summary>
        /// The rules below decide from <see cref="SmartContractDeployBinding.ReadPayload"/>; the dispatchers that run a
        /// contract call read only its Function and ContractUID. The reader takes Function, ContractUID, Data and MD5List
        /// in one step, so a call whose MD5List (or Data) is not text, for example <c>"MD5List":{}</c>, made it give up
        /// and report no function at all, while the dispatcher still ran the function: every rule that asks "is this a
        /// Burn(), a rewrite, a V1 function" passed, and the vault was burned, rewritten, or written to with the retired
        /// V1 ledger function (second path audit, 14 October 2026). From Globals.PathAuditRulesHeight a contract call
        /// that the dispatcher would run and the reader cannot read the same way is refused. Null when the rule passes.
        /// </summary>
        /// <summary>
        /// From Globals.PathAuditRulesHeight a vBTC transaction's Data names each key once, in one spelling, at every
        /// level. The chain reads its fields by exact key, the last of a repeated key winning; other readers (typed
        /// readers in this code, an exchange's deposit scanner) take another: <c>"Amount":5,"Amount":0.00000001</c> or an
        /// extra <c>"amount":5</c> credited one satoshi and showed five (fifth review, round 24). Private transactions'
        /// payloads have their own rules. Names and text values are plain printable ASCII; names are folded by hand over A-Z: a case-insensitive
        /// comparison of other characters follows each machine's ICU or NLS tables, and a key pair cased differently on
        /// one platform than another (U+A7C0/U+A7C1) split nodes by operating system (fifth review, round 25). Null when
        /// the rule passes.
        /// </summary>
        public static string? VbtcDataKeysAreDistinct(Transaction tx, long height)
        {
            if (tx?.Data == null || VerifiedXCore.Privacy.PrivateTransactionTypes.IsPrivateTransaction(tx.TransactionType)) return null;
            // From Globals.VbtcEnvelopeRulesHeight a vBTC transfer sent as a contract call is held to the same rule.
            if (tx.TransactionType.ToString().StartsWith("VBTC_V2_", StringComparison.Ordinal)
                    ? height < Globals.PathAuditRulesHeight
                    : height < Globals.VbtcEnvelopeRulesHeight || DispatchedCall(tx.Data, height).Function is not ("TransferVBTCV2()" or "TransferVBTCMultiV2()"))
                return null;
            JToken root;
            try { root = TextReads.TokenParse(tx.Data); }
            catch (Exception ex) { VerifiedXCore.Data.StateData.IsOutOfMemory(ex); return null; } // not JSON: the type's own rules judge it
            try { TextReads.Parsed(tx.Data, text => JToken.Parse(text, new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error })); }
            catch (Exception ex) { VerifiedXCore.Data.StateData.IsOutOfMemory(ex); return "This vBTC transaction's Data names a key twice."; }
            // Values too: lock ids, burn hashes and other identifiers are looked up through LiteDB's case-insensitive
            // collation and lowercased by consensus, both of which follow the same platform tables for other characters.
            static bool Ascii(string s) => s.All(c => c >= 0x20 && c <= 0x7E);
            // A contract call's body ("Data": the contract's code) is free text that nothing looks up; a web wallet sends it
            // as raw code with line breaks (mainnet block 6,544,281), not base64. Its key is still checked (round 27).
            static bool PlainAscii(JToken t) => t switch
            {
                JObject o => o.Properties().All(p => Ascii(p.Name) && (p.Name == "Data" && p.Value.Type == JTokenType.String || PlainAscii(p.Value))),
                JArray a => a.All(PlainAscii),
                JValue { Type: JTokenType.String } v => Ascii((string)v.Value!),
                _ => true,
            };
            if (!PlainAscii(root))
                return "This vBTC transaction's Data holds characters other than plain ASCII.";
            static string Fold(string name) => new string(name.Select(c => c >= 'A' && c <= 'Z' ? (char)(c + 32) : c).ToArray());
            static bool Respelled(JToken t) => t switch
            {
                JObject o => o.Properties().GroupBy(p => Fold(p.Name), StringComparer.Ordinal).Any(g => g.Count() > 1) || o.Properties().Any(p => Respelled(p.Value)),
                JArray a => a.Any(Respelled),
                _ => false,
            };
            return Respelled(root) ? "This vBTC transaction's Data names a key in two spellings." : null;
        }

        /// <summary>
        /// From Globals.PathAuditRulesHeight a transaction's addresses, and the identifiers consensus looks up by text —
        /// ADNR and BTC ADNR names and Bitcoin addresses, DecShop ids and URLs, vote topic ids — are printable ASCII.
        /// Those look-ups go through LiteDB's case-insensitive culture collation and culture lowercasing, which for other
        /// characters follow each machine's ICU or NLS tables: a name registered as U+A7C1 and taken again as U+A7C0
        /// was "already taken" on one platform and free on another, splitting the chain (fifth review, round 26). The
        /// fields are read as the rules read them. Null when the rule passes.
        /// </summary>
        public static string? IdentifiersArePlainAscii(Transaction tx, long height)
        {
            if (tx == null || height < Globals.PathAuditRulesHeight) return null;
            static bool Ascii(string? s) => s == null || s.All(c => c >= 0x20 && c <= 0x7E);
            if (!Ascii(tx.ToAddress) || !Ascii(tx.FromAddress))
                return "A transaction's addresses are plain ASCII.";
            if (string.IsNullOrEmpty(tx.Data)) return null;
            JObject j;
            try { j = TextReads.ObjectParse(tx.Data); }
            catch (Exception ex) { VerifiedXCore.Data.StateData.IsOutOfMemory(ex); return null; } // not an object: the type's own rules judge it
            // Each field on its own: one that cannot be read (a typed object given as a string) left the rest unchecked
            // when the whole switch shared one catch (fifth review, round 28).
            static string? Read(Func<string?> field) { try { return field(); } catch (Exception ex) { VerifiedXCore.Data.StateData.IsOutOfMemory(ex); return null; } }
            // An object or a list where a text belongs is not plain ASCII from its first line break on, which comes
            // before it is as long as the Data it was read from: no more of it is written out than that.
            var fieldChars = tx.Data.Length + 8;
            string? Text(JToken? field) => VerifiedXCore.Utilities.BoundedJson.TextOf(field, fieldChars);
            var fields = new List<string?>();
            switch (tx.TransactionType)
            {
                case TransactionType.ADNR:
                    foreach (var key in new[] { "Name", "BTCAddress", "BTCToAddress", "BTCFromAddress" })
                        fields.Add(Read(() => Text(j[key])));
                    break;
                case TransactionType.VOTE_TOPIC:
                    fields.Add(Read(() => j["Topic"]?.ToObject<TopicTrei>()?.TopicUID));
                    break;
                case TransactionType.VOTE:
                    fields.Add(Read(() => j["Vote"]?.ToObject<Vote>()?.TopicUID));
                    break;
                case TransactionType.DSTR:
                    fields.Add(Read(() => Text(j["UniqueId"])));
                    fields.Add(Read(() => j["DecShop"]?.ToObject<DecShop>()?.UniqueId));
                    fields.Add(Read(() => j["DecShop"]?.ToObject<DecShop>()?.DecShopURL));
                    break;
                case TransactionType.FTKN_TX:
                // The token functions run by Data.Function for every contract-call type (VerifyTX's contract switch and
                // UpdateTreis' dispatch), not for FTKN_TX alone: a vote under any of them is a real vote.
                case TransactionType.NFT_TX: case TransactionType.NFT_MINT: case TransactionType.NFT_BURN:
                case TransactionType.FTKN_MINT: case TransactionType.FTKN_BURN:
                case TransactionType.TKNZ_TX: case TransactionType.TKNZ_MINT: case TransactionType.TKNZ_BURN:
                case TransactionType.SC_TX: case TransactionType.SC_MINT: case TransactionType.SC_BURN:
                case TransactionType.TKNZ_WD_ARB: case TransactionType.TKNZ_WD_OWNER:
                    // Token votes and transfers (round 27): a topic id is checked against votes through the collation,
                    // and a transfer's own recipient and sender are looked up through it.
                    fields.Add(Read(() => Text(j["TopicUID"])));
                    fields.Add(Read(() => j["TokenVoteTopic"]?.ToObject<TokenVoteTopic>()?.TopicUID));
                    fields.Add(Read(() => Text(j["ToAddress"])));
                    fields.Add(Read(() => Text(j["FromAddress"])));
                    break;
                default:
                    return null;
            }
            return fields.All(Ascii) ? null : "This transaction names a name, address or id in characters other than plain ASCII.";
        }

        /// <summary>Lifetime vote topics a token may hold (its document is read whole by every transaction on the token).</summary>
        public const int MaxTokenTopics = 500;
        public const int MaxTopicNameLength = 128;
        public const int MaxTopicDescriptionLength = 1600;
        public const int MaxTopicIdLength = 128;
        /// <summary>Token accounts one address may hold, and the name and ticker lengths a token deploy may declare.</summary>
        public const int MaxTokenAccounts = 1000;
        public const int MaxTokenNameLength = 64;
        public const int MaxTokenTickerLength = 16;
        /// <summary>
        /// From Globals.TokenEntryBoundHeight: the characters an address's token entries may carry together (ids, names and
        /// tickers) before it takes another token. A thousand entries of tokens deployed within the name limits carry well
        /// under it; only entries of tokens deployed before those limits, with names of any length, reach it, far below the
        /// size at which the row could no longer be written.
        /// </summary>
        public const int MaxTokenAccountTextChars = 1_000_000;

        /// <summary>The characters <paramref name="accounts"/> carry in their ids, names and tickers.</summary>
        public static long TokenAccountsText(IEnumerable<TokenAccount>? accounts) =>
            accounts?.Sum(t => (long)(t?.SmartContractUID?.Length ?? 0) + (t?.TokenName?.Length ?? 0) + (t?.TokenTicker?.Length ?? 0)) ?? 0;

        /// <summary>
        /// Whether two balances add up without passing the largest amount a decimal holds. It does the addition itself, so it
        /// answers as the sum does, rounding included: a comparison with a difference, itself rounded, can let the sum throw.
        /// </summary>
        public static bool AddsWithoutOverflow(decimal a, decimal b)
        {
            // Two amounts of at most half the largest one add up within it: no exception for the balances every token holds.
            if (Math.Abs(a) <= HalfTheLargestAmount && Math.Abs(b) <= HalfTheLargestAmount) return true;
            try { _ = a + b; return true; }
            catch (OverflowException) { return false; }
        }

        /// <summary>decimal.MaxValue / 2 rounded down to a whole number: twice it is decimal.MaxValue less 1.</summary>
        private const decimal HalfTheLargestAmount = 39_614_081_257_132_168_796_771_975_167M;

        /// <summary>Whether <paramref name="accounts"/> may take a new token entry at <paramref name="height"/>: by count, and from Globals.TokenEntryBoundHeight by text.</summary>
        public static bool TokenAccountsHaveRoom(IReadOnlyCollection<TokenAccount>? accounts, long height) =>
            (accounts?.Count ?? 0) < MaxTokenAccounts && (height < Globals.TokenEntryBoundHeight || TokenAccountsText(accounts) < MaxTokenAccountTextChars);

        /// <summary>
        /// Why crediting <paramref name="scUID"/> to <paramref name="address"/> would add a token account the address has
        /// no room for; null when it has the token already or room for it. An address's token accounts sit in its account
        /// document, read whole by every transaction from or to it: anyone could add one with each token deployed and
        /// sent to it (round 33). The apply finds a holder's account by exact UID, as here.
        /// </summary>
        public static string? TokenAccountRoom(string? address, string? scUID, long height)
        {
            if (string.IsNullOrEmpty(address) || string.IsNullOrEmpty(scUID)) return null;
            var accounts = VerifiedXCore.Data.StateData.GetSpecificAccountStateTrei(address)?.TokenAccounts;
            if (accounts == null || TokenAccountsHaveRoom(accounts, height) || accounts.Any(x => x.SmartContractUID == scUID)) return null;
            return accounts.Count >= MaxTokenAccounts
                ? $"An address holds at most {MaxTokenAccounts} tokens; {address} holds no more."
                : $"An address's token entries carry at most {MaxTokenAccountTextChars} characters of ids, names and tickers; {address}'s take no more tokens.";
        }

        /// <summary>Addresses a token may ban, and the length of one.</summary>
        public const int MaxTokenBans = 5000;
        public const int MaxBanAddressLength = 64;

        /// <summary>
        /// From Globals.PathAuditRulesHeight, what a token transaction adds to a document read whole by later transactions
        /// is bounded. A token's vote topics were taken as sent, any number and up to the 30 KB transaction cap each: about
        /// 550 topics (about 0.3 VFX) made the token's document about 16 MB, and every transfer of the token (one fee)
        /// then read it four times on every node (fifth review, round 33). Null when the rule passes.
        /// </summary>
        public static string? TokenDocumentLimits(Transaction tx, long height)
        {
            // Every type the token functions run for, not FTKN_TX alone: VerifyTX and UpdateTreis dispatch them by Function.
            if (tx == null || height < Globals.PathAuditRulesHeight || !ContractFunctionTypes.Contains(tx.TransactionType) || string.IsNullOrEmpty(tx.Data))
                return null;
            JObject j;
            try { j = ConsensusData.ParseObjectNoDates(tx.Data, height); } // a date's text length must not follow the time zone
            catch (Exception ex) { VerifiedXCore.Data.StateData.IsOutOfMemory(ex); return null; } // not an object: the type's own rules judge it
            static T? Read<T>(Func<T?> field) where T : class { try { return field(); } catch (Exception ex) { VerifiedXCore.Data.StateData.IsOutOfMemory(ex); return null; } }
            // An object or a list where a text belongs names no function, contract or address: it is written out no
            // further than the Data it was read from is long.
            var fieldChars = tx.Data.Length + 8;
            string? Text(JToken? field) => VerifiedXCore.Utilities.BoundedJson.TextOf(field, fieldChars);
            var function = Read(() => Text(j["Function"]));
            var scUID = Read(() => Text(j["ContractUID"]));
            switch (function)
            {
                case "TokenVoteTopicCreate()":
                {
                    var topic = Read(() => j["TokenVoteTopic"]?.ToObject<TokenVoteTopic>());
                    if (topic == null) return null;
                    if ((topic.TopicName?.Length ?? 0) > MaxTopicNameLength
                        || (topic.TopicDescription?.Length ?? 0) > MaxTopicDescriptionLength
                        || (topic.TopicUID?.Length ?? 0) > MaxTopicIdLength
                        || (topic.SmartContractUID?.Length ?? 0) > MaxTopicIdLength)
                        return $"A token vote topic's name is at most {MaxTopicNameLength} characters, its description {MaxTopicDescriptionLength}, and its ids {MaxTopicIdLength}.";
                    var token = string.IsNullOrEmpty(scUID) ? null : SmartContractStateTrei.GetSmartContractState(scUID);
                    if ((token?.TokenDetails?.TokenTopicList?.Count ?? 0) >= MaxTokenTopics)
                        return $"A token holds at most {MaxTokenTopics} vote topics.";
                    return null;
                }
                case "TokenTransfer()":
                    return TokenAccountRoom(Read(() => Text(j["ToAddress"])), scUID, height);
                case "TokenMint()":
                    return TokenAccountRoom(Read(() => Text(j["FromAddress"])), scUID, height);
                case "TokenBanAddress()":
                {
                    // A ban was any string, up to the transaction cap, and any number of them (round 33).
                    var ban = Read(() => Text(j["BanAddress"]));
                    if ((ban?.Length ?? 0) > MaxBanAddressLength)
                        return $"A banned address is at most {MaxBanAddressLength} characters.";
                    var token = string.IsNullOrEmpty(scUID) ? null : SmartContractStateTrei.GetSmartContractState(scUID);
                    var bans = token?.TokenDetails?.AddressBlackList;
                    if (bans != null && bans.Count >= MaxTokenBans && !bans.Contains(ban ?? ""))
                        return $"A token bans at most {MaxTokenBans} addresses.";
                    return null;
                }
                default:
                    return null;
            }
        }

        public static string? ContractCallIsReadable(Transaction tx, long height)
        {
            if (tx?.Data == null || height < Globals.PathAuditRulesHeight) return null;
            if (!ContractCallTypes.Contains(tx.TransactionType)) return null;
            var call = DispatchedCall(tx.Data, height);
            if (string.IsNullOrWhiteSpace(call.Function)) return null; // nothing is dispatched
            var read = SmartContractDeployBinding.ReadPayload(tx.Data, height);
            if (!string.Equals(read.Function, call.Function, StringComparison.Ordinal) || !string.Equals(read.ContractUID, call.ContractUID, StringComparison.Ordinal))
                return "This transaction's contract call cannot be read: its Function, ContractUID, Data and MD5List must each be text.";
            // The two other fields the apply reads from the call. One that is not a plain value passed validation
            // (nothing here reads it) and made the apply throw on every node: a transaction mined and never applied.
            var fields = CallObject(tx.Data, height);
            if (fields != null && ((fields["Locators"] is { } locators && locators is not JValue) || (fields["Amount"] is { } amount && amount is not JValue)))
                return "This transaction's contract call cannot be read: its Locators and Amount must each be a plain value.";
            return null;
        }

        // ── A vault that is changing hands; a recipient that can hold vBTC ───────────────────────────────────────

        /// <summary>
        /// While a vault the chain watches is marked for a new owner (a sale in progress, a reserve account's delayed
        /// transfer), its owner moves no vBTC out of it: no transfer, withdrawal or bridge lock. The owner's balance is
        /// the vault's, and goes with it; a seller could put a transfer of all of it in the block that completes the
        /// sale, and the buyer paid for an empty vault (second path audit, 14 October 2026). Holders are not touched.
        /// Null when the rule passes.
        /// </summary>
        public static string? OwnerKeepsAVaultWholeWhileItChangesHands(Transaction tx)
        {
            if (tx == null || string.IsNullOrEmpty(tx.FromAddress)) return null;
            foreach (var (key, _) in SameBlockDebitGuard.GetDebits(tx))
            {
                if (key.Kind != SameBlockDebitGuard.LedgerKind.VbtcV2 || key.Holder != tx.FromAddress) continue;
                var contract = SmartContractStateTrei.GetSmartContractHeader(key.ContractUid);
                if (contract == null || contract.OwnerAddress != tx.FromAddress || (contract.NextOwner == null && !contract.IsLocked)) continue;
                if (!VerifiedXCore.Bitcoin.Attestation.BtcAttestBalance.IsAttestedVault(contract.SmartContractUID)) continue;
                return $"Vault {contract.SmartContractUID} is being transferred or sold. Its owner moves no vBTC out of it until that is completed or called back.";
            }
            return null;
        }

        /// <summary>
        /// From Globals.VaultChangingHandsHeight a watched vault is not transferred (Transfer()), put on sale (Sale_Start(),
        /// M_Sale_Start()) or sold (Sale_Complete(), M_Sale_Complete(): a deposit may be credited while the sale is open) while it
        /// holds more than <see cref="VerifiedXCore.Bitcoin.Attestation.BtcDepositMaturity.UsualTierSats"/>
        /// of deposits not yet buried as deep as their value asks: its seller would be paid in full for Bitcoin a
        /// reorganisation within the wait can still take back, and the buyer would carry that. Up to that amount the risk
        /// is an ordinary deposit's at the usual depth (and anyone can make a vault's small coin young by a large deposit
        /// elsewhere in the same Bitcoin block, so counting those would let anyone hold a sale up). Null when it passes.
        /// </summary>
        public static string? VaultChangesHandsWithMatureCoins(Transaction tx, long height)
        {
            if (height < Globals.VaultChangingHandsHeight || tx?.Data == null) return null;
            var (ok, _, uid, function, _) = TransactionUtility.GetSCTXFunctionAndUID(tx);
            if (!ok || string.IsNullOrEmpty(uid)) return null;
            var sale = tx.TransactionType == TransactionType.NFT_SALE
                && (function == "Sale_Start()" || function == "M_Sale_Start()" || function == "Sale_Complete()" || function == "M_Sale_Complete()");
            var move = ContractFunctionTypes.Contains(tx.TransactionType) && function == "Transfer()";
            if (!sale && !move) return null;
            uid = SmartContractStateTrei.GetSmartContractHeader(uid)?.SmartContractUID ?? uid;
            return YoungCoinsHoldBackAChangeOfHands(uid) is long young
                ? $"Vault {uid} holds {young} sats of deposits not yet buried as deep as their value asks; it changes hands once they are."
                : null;
        }

        /// <summary>
        /// The sats of deposits not yet buried as deep as their value asks that a watched vault holds, when they are more than
        /// <see cref="VerifiedXCore.Bitcoin.Attestation.BtcDepositMaturity.UsualTierSats"/> (the vault does not change hands
        /// then); null otherwise. The rule <see cref="VaultChangesHandsWithMatureCoins"/> and a reserve's delayed transfer as it
        /// settles (StateData.UpdateTreiFromReserve) read it alike.
        /// </summary>
        public static long? YoungCoinsHoldBackAChangeOfHands(string uid)
        {
            if (!VerifiedXCore.Bitcoin.Attestation.BtcAttestBalance.IsAttestedVault(uid)) return null;
            var young = VerifiedXCore.Bitcoin.Attestation.BtcDepositMaturity.YoungSats(uid);
            return young > VerifiedXCore.Bitcoin.Attestation.BtcDepositMaturity.UsualTierSats ? young : null;
        }

        /// <summary>
        /// From Globals.PathAuditRulesHeight vBTC is transferred to an address somebody can sign for: a VFX address (a
        /// reserve account's included), not a shielded address, a name, or one of the chain's placeholder addresses.
        /// The ledger credits the transaction's ToAddress as it stands, and a balance under a key nobody holds is lost:
        /// its owner cannot take it back. Null when the rule passes.
        /// </summary>
        /// <summary>The placeholder recipients consensus never credits (as VerifyTX and the apply list them).</summary>
        private static readonly HashSet<string> PlaceholderRecipients = new(StringComparer.Ordinal)
        {
            "Adnr_Base", "DecShop_Base", "Topic_Base", "Vote_Base", "Reserve_Base", "Token_Base", "TW_Base",
        };

        /// <summary>
        /// From Globals.PathAuditRulesHeight VFX is sent (TX) or unshielded (VFX_UNSHIELD) to an address somebody can sign
        /// for. Both credit the ToAddress as written, and validation took a shielded address or an ADNR name: the VFX sat
        /// under a key nobody holds (fifth review, round 27; the vBTC rule below is the same). Null when the rule passes.
        /// </summary>
        public static string? VfxRecipientCanHoldIt(Transaction tx, long height)
        {
            if (tx == null || height < Globals.PathAuditRulesHeight) return null;
            if (tx.TransactionType != TransactionType.TX && tx.TransactionType != TransactionType.VFX_UNSHIELD) return null;
            var to = tx.ToAddress ?? "";
            if (tx.TransactionType == TransactionType.TX && PlaceholderRecipients.Contains(to)) return null;
            return !to.StartsWith(VerifiedXCore.Privacy.ShieldedAddressConstants.Prefix, StringComparison.Ordinal) && AddressValidateUtility.ValidateRBXAddress(to)
                ? null
                : "VFX can only be sent to a VFX address (not a shielded address or a name): nobody could spend it there.";
        }

        /// <summary>
        /// From Globals.ReserveNonTransferAmountHeight a reserve (xRBX) sender's transaction other than a TX carries no
        /// Amount. The apply debits a non-TX amount at once without locking it, and CallBack() and Recover() return only
        /// TX amounts, so a stolen vault key destroyed the balance the recovery key exists to save. Register() still pays
        /// the registration cost: it is sent before the reserve has a recovery address. Null when the rule passes.
        /// </summary>
        public static string? ReserveMovesVfxOnlyByTransfer(Transaction tx, long height)
        {
            if (tx == null || height < Globals.ReserveNonTransferAmountHeight) return null;
            if (!(tx.FromAddress ?? "").StartsWith("xRBX") || tx.TransactionType == TransactionType.TX || tx.Amount == 0M) return null;
            if (tx.TransactionType == TransactionType.RESERVE && DispatchedCall(tx.Data, height).Function == "Register()") return null;
            return "A reserve account sends VFX only in a TX: its other transactions carry no amount.";
        }

        /// <summary>
        /// A transaction's ToAddress is this network's: from Globals.RecipientNetworkByteHeight in a block, and at every
        /// height at admission (a node does not admit what would strand the sender's funds). Validation checked only an
        /// address's length, Base58 form and checksum, so a testnet address on mainnet, or a Bitcoin-style version-0 one,
        /// was credited and nobody could ever spend it. Base sentinels, reserve (xRBX) and shielded addresses and names
        /// keep their own rules; private transactions other than unshields have their own address rules. Null when it passes.
        /// </summary>
        public static string? RecipientIsThisNetworks(Transaction tx, long height, bool admission)
        {
            if (tx == null || (!admission && height < Globals.RecipientNetworkByteHeight)) return null;
            if (VerifiedXCore.Privacy.PrivateTransactionTypes.IsPrivateTransaction(tx.TransactionType)
                && tx.TransactionType != TransactionType.VFX_UNSHIELD && tx.TransactionType != TransactionType.VBTC_V2_UNSHIELD)
                return null;
            if (PlaceholderRecipients.Contains(tx.ToAddress ?? "")) return null;
            return AddressValidateUtility.IsOtherNetworksAddress(tx.ToAddress)
                ? "The recipient is an address of another network: nothing sent there could ever be spent."
                : null;
        }

        /// <summary>
        /// From Globals.PathAuditRulesHeight no transaction (other than a private one, which has its own address rules) is
        /// addressed to a registered name: validation resolved the name through the node's own name table and accepted it,
        /// but every apply credits or assigns the ToAddress as written, so the VFX, token, NFT or name went to the literal
        /// string, and the verdict depended on the local table. Null when the rule passes.
        /// </summary>
        public const string RecipientIsANameReason = "A transaction is addressed to the address a name resolves to, not to the name.";

        public static string? RecipientIsNotAName(Transaction tx, long height)
        {
            if (tx == null || height < Globals.PathAuditRulesHeight) return null;
            if (VerifiedXCore.Privacy.PrivateTransactionTypes.IsPrivateTransaction(tx.TransactionType)) return null;
            var to = tx.ToAddress ?? "";
            if (PlaceholderRecipients.Contains(to)) return null;
            var looksLikeName = to.Contains(".vfx", StringComparison.OrdinalIgnoreCase) || to.Contains(".rbx", StringComparison.OrdinalIgnoreCase);
            return looksLikeName && !AddressValidateUtility.ValidateRBXAddress(to)
                ? RecipientIsANameReason
                : null;
        }

        /// <summary>The contract functions whose apply reads its Data only in the array form.</summary>
        public static readonly string[] ArrayFormContractFunctions = { "Update()", "Transfer()", "Burn()", "Evolve()", "Devolve()", "ChangeEvolveStateSpecific()" };

        /// <summary>
        /// From Globals.ContractPayloadArrayHeight a call to one of <see cref="ArrayFormContractFunctions"/> carries its Data as
        /// an array whose first element is the call: their applies read nothing else, so any other shape was mined with no
        /// effect. Null when the rule passes.
        /// </summary>
        public static string? ContractCallIsArrayForm(Transaction tx, long height)
        {
            if (tx == null || height < Globals.ContractPayloadArrayHeight) return null;
            if (!ContractCallTypes.Contains(tx.TransactionType)) return null;
            var function = DispatchedCall(tx.Data, height).Function;
            if (function == null || !ArrayFormContractFunctions.Contains(function)) return null;
            try
            {
                if (ConsensusData.ParseArray(tx.Data, height)[0] is JObject) return null;
            }
            catch (Exception ex) { VerifiedXCore.Data.StateData.IsOutOfMemory(ex); }
            return $"{function} carries its call as an array whose first element is the call.";
        }

        public static string? VbtcRecipientCanHoldIt(Transaction tx, long height)
        {
            if (tx == null || height < Globals.PathAuditRulesHeight) return null;
            var function = tx.TransactionType == TransactionType.VBTC_V2_TRANSFER ? "TransferVBTCV2()" : DispatchedCall(tx.Data, height).Function;
            if (tx.TransactionType != TransactionType.VBTC_V2_TRANSFER && function != "TransferVBTCV2()" && function != "TransferVBTCMultiV2()") return null;
            var to = tx.ToAddress ?? "";
            return !to.StartsWith(VerifiedXCore.Privacy.ShieldedAddressConstants.Prefix, StringComparison.Ordinal) && AddressValidateUtility.ValidateRBXAddress(to)
                ? null
                : "vBTC can only be transferred to a VFX address (not a shielded address, a name or a placeholder): nobody could spend it there.";
        }

        // ── NEW-26 (follow-up): a vBTC V2 vault's code never changes after creation ─────────────────────────────

        /// <summary>The contract functions whose apply overwrites the stored ContractData with the carried body.</summary>
        public static readonly string[] ContractRewritingFunctions = { "Update()", "Transfer()", "Evolve()", "Devolve()", "ChangeEvolveStateSpecific()" };

        /// <summary>
        /// Update(), Transfer() and the Evolve functions write the body they carry over the stored ContractData, so the owner
        /// of a vBTC V2 vault could replace its code after creation - including the DepositAddress and the DKG data every
        /// vault reader and the NEW-26 rule rely on (review round 7). On a vault, the carried body must equal the stored code
        /// exactly: honest transfers resend it unchanged (all 8 mainnet and 1 testnet vault transfers did; no vault was ever
        /// updated or evolved), and an empty body (which would wipe the code) is refused. Reads the payload exactly as the
        /// StateData dispatcher does (case-sensitive "Data"/"ContractUID"). From Globals.RewriteRuleTypesHeight it judges
        /// only the types whose call is dispatched (<see cref="JudgedRewriteType"/>); with no height, every type, as below
        /// it. Null when the rule passes.
        /// </summary>
        public static string? VaultCodeUnchanged(Transaction tx, long? height = null)
        {
            if (tx?.Data == null || (height is long judged && !JudgedRewriteType(tx, judged))) return null;
            var payload = SmartContractDeployBinding.ReadPayload(tx.Data);
            if (payload.Function == null || !ContractRewritingFunctions.Contains(payload.Function) || string.IsNullOrEmpty(payload.ContractUID))
                return null;
            var stored = SmartContractStateTrei.GetSmartContractState(payload.ContractUID);
            if (stored == null || !VBTCService.IsVbtcV2Contract(stored))
                return null;
            return string.Equals(payload.Data, stored.ContractData, StringComparison.Ordinal)
                ? null
                : "A vBTC V2 vault's contract code cannot be changed after creation.";
        }

        // ── A rewrite's sender is checked before any rule reads a contract body ─────────────────────────────────

        /// <summary>The transaction types whose contract call VerifyTX's function dispatch checks.</summary>
        private static readonly HashSet<TransactionType> VerifiedContractCallTypes = new()
        {
            TransactionType.NFT_TX, TransactionType.NFT_MINT, TransactionType.NFT_BURN,
            TransactionType.FTKN_MINT, TransactionType.FTKN_TX, TransactionType.FTKN_BURN,
            TransactionType.TKNZ_MINT, TransactionType.TKNZ_TX, TransactionType.TKNZ_BURN,
            TransactionType.SC_MINT, TransactionType.SC_TX, TransactionType.SC_BURN,
            TransactionType.TKNZ_WD_ARB, TransactionType.TKNZ_WD_OWNER,
        };

        /// <summary>The vBTC transactions whose Data carries amounts and fee rates their senders write.</summary>
        private static readonly HashSet<TransactionType> VbtcAmountTypes = new()
        {
            TransactionType.VBTC_V2_TRANSFER, TransactionType.VBTC_V2_WITHDRAWAL_REQUEST, TransactionType.VBTC_V2_COIN_PIN,
            TransactionType.VBTC_V2_BRIDGE_LOCK, TransactionType.VBTC_V2_BRIDGE_UNLOCK, TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK,
            TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC,
        };

        /// <summary>The reason a vBTC amount or fee rate written other than as a JSON number is refused.</summary>
        internal const string AmountNotANumberReason = "A vBTC transaction's amounts and fee rates are JSON numbers, and its sats and fee rates whole ones.";

        /// <summary>
        /// From Globals.CanonicalReadsHeight a vBTC transaction's Amount and TotalAmount (and each of its Inputs' Amount and
        /// its Allocations' UnlockAmount) are JSON numbers, and its AmountSats, TotalAmountSats and FeeRate whole JSON numbers. Their readers convert text too, with thousands
        /// separators, a sign and spaces ("5,5" read as 55), and round a fraction where a whole number is meant, so one value
        /// had many spellings and a decimal comma asked for ten times the amount. Null when the rule passes; Data that does
        /// not read as strict JSON is left to the transaction's own rules.
        /// </summary>
        public static string? AmountsAreNumbers(Transaction tx, long height)
        {
            if (tx?.Data == null || height < Globals.CanonicalReadsHeight || !VbtcAmountTypes.Contains(tx.TransactionType)) return null;
            if (!ConsensusData.TryRead(tx.Data, out var root, out _)) return null;
            static bool Number(JToken? t) => t == null || t.Type is JTokenType.Integer or JTokenType.Float or JTokenType.Null;
            static bool Whole(JToken? t) => t == null || t.Type is JTokenType.Integer or JTokenType.Null;
            static bool Read(JToken? t) => t is not JObject o
                || (Number(o["Amount"]) && Number(o["TotalAmount"]) && Whole(o["AmountSats"]) && Whole(o["TotalAmountSats"]) && Whole(o["FeeRate"])
                    && (o["Inputs"] is not JArray inputs || inputs.All(i => i is not JObject input || Number(input["Amount"])))
                    && (o["Allocations"] is not JArray allocations || allocations.All(a => a is not JObject allocation || Number(allocation["UnlockAmount"]))));
            var ok = root is JArray items ? items.All(Read) : Read(root);
            return ok ? null : AmountNotANumberReason;
        }

        /// <summary>
        /// The refusal VerifyTX's function dispatch gives a rewriting call (<see cref="ContractRewritingFunctions"/>) from
        /// an address that may not make it: Update() and Transfer() from anyone but the stored contract's owner, and the
        /// Evolve functions from anyone but its minter or to anyone but its owner; and any of them on a locked contract, or
        /// Update() and Transfer() on one with a next owner assigned. A Burn() too, which the vault and legacy vBTC rules read
        /// the body for: from anyone but the owner, from a reserve account, or of a locked contract. The rules that read a contract body run
        /// before that dispatch, so this runs ahead of them and a call the dispatch refuses never has a body read for it.
        /// The call is read exactly as the dispatch reads it and the same stored record is checked, so the dispatch refuses
        /// every call this refuses: only which refusal comes first changes. Reads the contract's header, never its body.
        /// Null when the rule passes.
        /// </summary>
        public static string? RewriteSenderRefusal(Transaction tx, long dataReaderHeight)
        {
            if (tx?.Data == null || !VerifiedContractCallTypes.Contains(tx.TransactionType)) return null;
            string? function = "", uid = "";
            var read = false;
            if (ConsensusData.IsStrict(dataReaderHeight))
            {
                (function, uid) = CallOf(ConsensusData.TryRead(tx.Data, out var root, out _) ? root : null);
                read = true;
            }
            try
            {
                if (!read)
                {
                    var first = ConsensusData.ParseArrayNoDates(tx.Data, dataReaderHeight)![0];
                    function = (string?)first["Function"];
                    uid = (string?)first["ContractUID"];
                    read = true;
                }
            }
            catch (Exception ex) { VerifiedXCore.Data.StateData.IsOutOfMemory(ex); }
            try
            {
                if (!read)
                {
                    var obj = ConsensusData.ParseObjectNoDates(tx.Data, dataReaderHeight);
                    uid = obj["ContractUID"]?.ToObject<string?>();
                    function = obj["Function"]?.ToObject<string?>();
                }
            }
            catch (Exception ex) { VerifiedXCore.Data.StateData.IsOutOfMemory(ex); }
            if (function == null || (function != "Burn()" && !ContractRewritingFunctions.Contains(function))) return null;
            if (function == "Burn()" && tx.FromAddress.StartsWith("xRBX")) return "A reserve account may not burn a smart contract.";
            var stored = SmartContractStateTrei.GetSmartContractHeader(uid!);
            if (stored == null) return null; // the dispatch refuses a missing contract itself
            // In the dispatch's order for each function; the locked and next-owner checks are the dispatch's too.
            return function switch
            {
                "Update()" when tx.FromAddress != stored.OwnerAddress => "You are attempting to update a SC you don't own.",
                "Update()" when stored.IsLocked => "You are attempting to update a SC that is locked.",
                "Update()" when stored.NextOwner != null => "You are attempting to update a SC that has a new owner assigned to it.",
                "Transfer()" when tx.FromAddress != stored.OwnerAddress => "You are attempting to transfer a Smart contract you don't own.",
                "Transfer()" when stored.IsLocked => "You are attempting to transfer a Smart contract that is locked.",
                "Transfer()" when stored.NextOwner != null => "You are attempting to transfer a Smart contract that has a new owner assigned to it.",
                "Burn()" when stored.IsLocked => "You are attempting to burn a Smart contract that is locked.",
                "Burn()" when tx.FromAddress != stored.OwnerAddress => "You are attempting to burn a Smart contract you don't own.",
                "Evolve()" when stored.IsLocked => "You are attempting to evolve a Smart contract that is locked.",
                "Evolve()" when tx.FromAddress != stored.MinterAddress || tx.ToAddress != stored.OwnerAddress => "You are attempting to evolve a Smart contract you don't own.",
                "Devolve()" when stored.IsLocked => "You are attempting to devolve a Smart contract that is locked.",
                "Devolve()" when tx.FromAddress != stored.MinterAddress || tx.ToAddress != stored.OwnerAddress => "You are attempting to devolve a Smart contract you don't own.",
                "ChangeEvolveStateSpecific()" when stored.IsLocked => "You are attempting to evolve/devolve a Smart contract that is locked.",
                "ChangeEvolveStateSpecific()" when tx.FromAddress != stored.MinterAddress || tx.ToAddress != stored.OwnerAddress => "You are attempting to devolve/evolve a Smart contract you don't own.",
                _ => null,
            };
        }

        // ── A vBTC V2 vault is never burned, and its UID is never created twice ─────────────────────────────────

        /// <summary>How long after its UID was made a vault may still be created (the UID ends in the time it was made).</summary>
        public const long VaultUidFreshSeconds = 7 * 24 * 60 * 60;
        /// <summary>The same for a vault the chain watches, from Globals.PathAuditRulesHeight: inside the look-back its Bitcoin is watched from.</summary>
        public const long WatchedVaultUidFreshSeconds = 12 * 60 * 60;
        /// <summary>How far ahead of its creation a vault's UID may be dated (two clocks apart).</summary>
        public const long VaultUidAheadSeconds = 60 * 60;

        /// <summary>
        /// The time a vault's UID ends in, when it was made; null when it ends in none. One reading for the chain's rule
        /// (<see cref="VaultUidIsNew"/>), the validators that join the UID's key ceremony (FrostDkgAttestation.UidDatedAheadRefusal) and
        /// those that keep the key's shares until no block takes the vault (FrostKeyBackupService.DeleteAbandonedKeyPackagesAsync).
        /// </summary>
        internal static long? VaultUidMadeAt(string? uid) =>
            uid != null && uid.LastIndexOf(':') is >= 0 and var colon
            && long.TryParse(uid.AsSpan(colon + 1), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var made) ? made : null;

        /// <summary>
        /// Burn() deletes a contract's state record. A vault's ledger is on that record, so burning a vault destroys
        /// every holder's vBTC, strands the Bitcoin, and (with <see cref="VaultUidIsNew"/> missing) let the owner start
        /// the same vault again with an empty ledger. Refused for a vault the chain watches at any height, and for
        /// every vBTC V2 vault from Globals.VaultBurnRuleHeight. Reads the payload exactly as the StateData dispatcher
        /// does. Null when the rule passes.
        /// </summary>
        public static string? VaultNotBurned(Transaction tx, long height)
        {
            if (tx?.Data == null) return null;
            var payload = SmartContractDeployBinding.ReadPayload(tx.Data, height);
            if (payload.Function != "Burn()" || string.IsNullOrEmpty(payload.ContractUID)) return null;
            var stored = SmartContractStateTrei.GetSmartContractState(payload.ContractUID);
            if (stored == null || !VBTCService.IsVbtcV2Contract(stored)) return null;
            if (height < Globals.VaultBurnRuleHeight && !VerifiedXCore.Bitcoin.Attestation.BtcAttestBalance.IsAttestedVault(stored.SmartContractUID))
                return null;
            return VaultBurnRefusal;
        }

        internal const string VaultBurnRefusal = "A vBTC V2 vault cannot be burned: its ledger, every holder's vBTC and the record of its Bitcoin live on the contract.";

        private const string VaultCreatedBefore = "This vBTC V2 vault was created before; a vault's UID is never created twice.";

        /// <summary>From Globals.PathAuditRulesHeight nothing is created under a UID a Burn() retired (RetiredContractUid).</summary>
        public static string? CreatedUidWasNeverBurned(Transaction tx, long height) =>
            height < Globals.PathAuditRulesHeight ? null : CreatedUidWasNeverBurned(height, CreatedContractUid(tx, height));

        /// <summary><see cref="CreatedUidWasNeverBurned(Transaction, long)"/> for the UID the creation names (read once by the caller).</summary>
        internal static string? CreatedUidWasNeverBurned(long height, string? uid)
        {
            if (height < Globals.PathAuditRulesHeight) return null;
            return uid != null && RetiredContractUid.IsRetired(uid)
                ? $"Contract UID {uid} was burned; a burned contract's UID is never created again."
                : null;
        }

        /// <summary>
        /// From Globals.VaultUidBoundHeight no contract of any kind (a vault, an NFT, a token) is created under a vault UID made
        /// for another address (FrostDkgAttestation.IsBoundUidForm): a UID seen in an owner's key ceremony, taken first by
        /// any creation, would make the owner's vault creation fail. Null when the rule passes.
        /// </summary>
        public static string? CreatedUidIsNotAnothersVault(Transaction tx, long height) =>
            height < Globals.VaultUidBoundHeight ? null : CreatedUidIsNotAnothersVault(tx, height, CreatedContractUid(tx, height));

        /// <summary><see cref="CreatedUidIsNotAnothersVault(Transaction, long)"/> for the UID the creation names (read once by the caller).</summary>
        internal static string? CreatedUidIsNotAnothersVault(Transaction tx, long height, string? uid)
        {
            if (height < Globals.VaultUidBoundHeight) return null;
            return uid != null && VerifiedXCore.Bitcoin.FROST.FrostDkgAttestation.IsBoundUidForm(uid)
                   && !VerifiedXCore.Bitcoin.FROST.FrostDkgAttestation.UidBoundTo(uid, tx.FromAddress)
                ? "This UID is a vBTC V2 vault UID made for another address; only that address creates a contract under it."
                : null;
        }

        /// <summary>
        /// No contract is created under the UID of a vault the chain watches or ever watched: its deposit script, its
        /// coins and its withdrawals are kept under that UID and are never deleted. Any creation, at any height (only
        /// these rules write a watched script). Null when the rule passes.
        /// </summary>
        public static string? CreatedUidWasNeverWatched(Transaction tx, long height) => CreatedUidWasNeverWatched(CreatedContractUid(tx, height));

        /// <summary><see cref="CreatedUidWasNeverWatched(Transaction, long)"/> for the UID the creation names (read once by the caller).</summary>
        internal static string? CreatedUidWasNeverWatched(string? uid)
        {
            if (uid == null) return null;
            if (VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.ScriptRowForVault(uid) != null) return VaultCreatedBefore;
            // Nor under the UID the chain fixed for a due key's successor (plan 8.8): an S3C vault made in seconds by a
            // few validators under it blocked the re-key, attempt after attempt (fourth review, round 3).
            if (VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.Db != null && VerifiedXCore.Bitcoin.Attestation.BtcVaultKeys.DueKeyClaiming(uid) is { } dueVault)
                return $"This UID is the one fixed for vault {dueVault}'s next key; no contract is created under it.";
            // Nor under the UID of a vault's later key (plan 8.8): its holders file that key's shares under it.
            return VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.Db?.GetCollection<VerifiedXCore.Bitcoin.Attestation.VaultDepositScriptRow>(VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.Scripts)
                       .Exists(x => x.KeyUID == uid) == true
                ? "This UID is a vault key's; no contract is created under it."
                : null;
        }

        /// <summary>
        /// Why the state refuses a creation whatever its body says: its UID is a watched vault's, another address's, a burned
        /// contract's or an existing one's, each in the words of the rule that says so further on. No code is run: outside a
        /// block it is asked before the body is read, so a creation overtaken by another of the same UID costs no read. Null for
        /// none, and for any other transaction.
        /// </summary>
        public static string? CreationRefusedByState(Transaction tx, long height) =>
            CreatedContractUid(tx, height) is { } uid ? CreationRefusedByState(tx, height, uid, () => TransactionUtility.GetSCTXFunctionAndUID(tx).Item4) : null;

        /// <summary>
        /// <see cref="CreationRefusedByState(Transaction, long)"/> for the UID the creation names and its function, read once by the
        /// caller from the text (the block producer's facts, CandidateFacts): the state is read, the text is not.
        /// </summary>
        internal static string? CreationRefusedByState(Transaction tx, long height, string uid, Func<string?> function)
        {
            if ((CreatedUidWasNeverWatched(uid) ?? CreatedUidIsNotAnothersVault(tx, height, uid) ?? CreatedUidWasNeverBurned(height, uid)) is { } taken) return taken;
            var vault = tx.TransactionType == TransactionType.VBTC_V2_CONTRACT_CREATE;
            if ((!vault && !VerifiedContractCallTypes.Contains(tx.TransactionType)) || SmartContractStateTrei.GetSmartContractHeader(uid) == null) return null;
            return vault ? VaultAlreadyMinted
                : function() == "TokenDeploy()" ? ContractAlreadyDeployed : ContractAlreadyMinted;
        }

        public const string ContractAlreadyMinted = "This smart contract has already been minted.";
        public const string ContractAlreadyDeployed = "This smart contract has already been deployed.";
        public const string VaultAlreadyMinted = "This vBTC V2 smart contract has already been minted.";

        /// <summary>
        /// A vault is created once. What is kept outside a vault's state record (its withdrawals, its bridge locks) is
        /// kept under its UID and outlives the record, so a second creation under the same UID would inherit all of it
        /// with an empty ledger. From Globals.VaultBurnRuleHeight a vault's creation is refused when its UID has mined
        /// withdrawals or bridge locks, or when the UID was not made recently: a UID ends in the time it was made, and a
        /// vault's creation follows its key ceremony within minutes, so an old creation cannot be sent again later.
        /// Called for a creation that carries a TokenizationV2 feature. Null when the rule passes.
        /// </summary>
        public static string? VaultUidIsNew(Transaction tx, string uid, long height)
        {
            const string again = VaultCreatedBefore;
            if (height < Globals.VaultBurnRuleHeight) return null;

            if (VBTCWithdrawalRequest.GetVBTCWithdrawalRequestDb() is { } requests
                && VBTCWithdrawalRequest.RowsOfContract(requests, uid).Any(x => x.TransactionHash != null && x.TransactionHash != ""))
                return again;
            if (VBTCBridgeLockState.AnyOfVault(uid))
                return again;

            if (VaultUidMadeAt(uid) is not { } made)
                return "A vBTC V2 vault's UID ends in the time it was made (the UID the key ceremony ran under).";
            // From the height a vault's UID is made from its owner's address: a vault created under another's UID (one seen in
            // that owner's key ceremony, created first) made the owner's creation fail and its deposit address the creator's.
            if (height >= Globals.VaultUidBoundHeight && !VerifiedXCore.Bitcoin.FROST.FrostDkgAttestation.UidBoundTo(uid, tx.FromAddress))
                return "A vBTC V2 vault's UID is made from its owner's address: this one was not made for the address creating the vault.";
            if (made > tx.Timestamp + VaultUidAheadSeconds || made < tx.Timestamp - VaultUidFreshSeconds)
                return $"This vBTC V2 vault's UID was not made within the last {VaultUidFreshSeconds / 86400} days. Run the key ceremony again for a new vault.";
            if (height >= Globals.PathAuditRulesHeight)
            {
                // A vault the chain watches is watched from about a day of Bitcoin blocks before its creation. Its
                // deposit address exists from its key ceremony, so a vault created days after the ceremony could have
                // Bitcoin at its address from before that window, which no report can then credit and no withdrawal
                // can spend. Twelve hours keeps the ceremony inside the window.
                if (made < tx.Timestamp - WatchedVaultUidFreshSeconds && VerifiedXCore.Bitcoin.Attestation.BtcAttestRules.Recording(height))
                    return $"This vBTC V2 vault's UID was not made within the last {WatchedVaultUidFreshSeconds / 3600} hours. Run the key ceremony again for a new vault.";
                // And a vault burned just before burning stopped cannot come back: no vault is created under a UID
                // from before these rules (a UID may be dated up to an hour ahead of its transaction).
                var before = VerifiedXCore.Data.BlockchainData.PathAuditRulesBlockTime(Globals.PathAuditRulesHeight - 1, height);
                if (before != null && made < before.Value + 3600 + Globals.MaxFutureSkewSeconds)
                    return "This vBTC V2 vault's UID was made before the present rules started. Run the key ceremony again for a new vault.";
            }
            return null;
        }

        // ── Fund-loss audit item 4: a contract that is not a vault cannot become one by rewrite ──────────────────

        /// <summary>
        /// From Globals.VaultRewriteRulesHeight, the body carried by a rewriting function for a stored contract that is
        /// NOT a vBTC V2 vault must not decompile to a TokenizationV2 feature. The DKG attestation (NEW-26) runs on
        /// creations only and VaultCodeUnchanged only protects contracts already recognised as vaults, so an owner could
        /// Update() a plain NFT into a vault naming any deposit address and FROST group key. A body identical to the
        /// stored one is never decompiled (honest transfers resend it unchanged). From Globals.RewriteRuleTypesHeight it
        /// judges only the types whose call is dispatched (<see cref="JudgedRewriteType"/>), and reads no body for another.
        /// Null when the rule passes.
        /// </summary>
        public static string? VaultNotCreatedByRewrite(Transaction tx, long height)
        {
            if (tx?.Data == null || height < Globals.VaultRewriteRulesHeight || !JudgedRewriteType(tx, height)) return null;
            var payload = SmartContractDeployBinding.ReadPayload(tx.Data, height);
            if (payload.Function == null || !ContractRewritingFunctions.Contains(payload.Function)
                || string.IsNullOrEmpty(payload.ContractUID) || string.IsNullOrEmpty(payload.Data))
                return null;
            var stored = SmartContractStateTrei.GetSmartContractState(payload.ContractUID);
            if (stored == null || VBTCService.IsVbtcV2Contract(stored))
                return null; // missing: the function's own rule; a vault: VaultCodeUnchanged
            if (string.Equals(payload.Data, stored.ContractData, StringComparison.Ordinal))
                return null;
            // (From Globals.PathAuditRulesHeight a body whose code is not timeless is never a vault to any reader, so it
            // is not run to ask: its answer could differ on a node that validates this block later.)
            if (height >= Globals.PathAuditRulesHeight && !ContractCodeIsTimeless(payload.Data)) return null;
            return CarriesTokenizationV2(payload.Data)
                ? "A contract that is not a vBTC V2 vault cannot be given a TokenizationV2 feature; vaults are created only with a validator-attested key ceremony."
                : null;
        }

        /// <summary>Whether a carried contract body decompiles to a contract with a TokenizationV2 feature. Throws nothing but a fault of this node (NodeStateFaultException).</summary>
        public static bool CarriesTokenizationV2(string? body)
        {
            if (string.IsNullOrEmpty(body)) return false;
            try
            {
                var scMain = SmartContractMain.ReadCarriedInMemory(body);
                return scMain?.Features?.Any(f => f != null && f.FeatureName == FeatureName.TokenizationV2) == true;
            }
            catch (Exception ex) when (ex is not VerifiedXCore.Data.NodeStateFaultException) { return false; }
        }

        // ── Fund-loss audit item 9: a contract's Royalty feature never changes after creation ────────────────────

        /// <summary>
        /// From Globals.RoyaltyRewriteRulesHeight, the body carried by a rewriting function must keep the stored body's
        /// Royalty feature exactly (present or not, amount, pay-to address). Evolve()/Devolve() check only not-locked,
        /// sender == minter and recipient == owner, then overwrite the body, and a sale reads the royalty from the current
        /// body: the original minter could rewrite a sold NFT to a 99.99% royalty to itself whenever it was unlocked. A
        /// body identical to the stored one is never decompiled. An empty or missing body is written over the stored one
        /// too, so it is a body with no royalty: skipped, it let a royalty-free rewrite after it pass as "none to none"
        /// (#208, D18). Null when the rule passes.
        /// </summary>
        public static string? RoyaltyUnchangedByRewrite(Transaction tx, long height)
        {
            if (tx?.Data == null || height < Globals.RoyaltyRewriteRulesHeight || !JudgedRewriteType(tx, height)) return null;
            var payload = SmartContractDeployBinding.ReadPayload(tx.Data, height);
            if (payload.Function == null || !ContractRewritingFunctions.Contains(payload.Function)
                || string.IsNullOrEmpty(payload.ContractUID))
                return null;
            var stored = SmartContractStateTrei.GetSmartContractState(payload.ContractUID);
            if (stored == null || string.Equals(payload.Data ?? "", stored.ContractData ?? "", StringComparison.Ordinal))
                return null;
            var before = StoredFeatures(stored.ContractData).Royalty;
            // An empty body is written over the stored one as it is, so it carries no Royalty: passing it let the next
            // rewrite be compared against a body that had already lost it.
            var after = string.IsNullOrEmpty(payload.Data) ? null : ComparedRoyalty(RoyaltyOf(payload.Data));
            if (before == null && after == null) return null;
            if (before != null && after != null
                && before.Value.Amount == after.Value.Amount
                && string.Equals(before.Value.PayToDigest, after.Value.PayToDigest, StringComparison.Ordinal))
                return null;
            return $"A contract's Royalty feature cannot be changed after creation (stored: {Describe(before)}; carried: {Describe(after)}).";
        }

        internal const string NotEvolvingMessage = "Only a contract with the Evolving feature can be evolved or devolved.";

        /// <summary>The functions through which a contract's minter rewrites a sold NFT's body.</summary>
        private static readonly HashSet<string> EvolutionFunctions = new(StringComparer.Ordinal) { "Evolve()", "Devolve()", "ChangeEvolveStateSpecific()" };

        /// <summary>
        /// From Globals.EvolveRulesHeight Evolve(), Devolve() and ChangeEvolveStateSpecific() apply only to a contract with
        /// the Evolving feature, and carry a whole body that keeps it. They are the minter's, with no owner signature, and
        /// the apply writes the carried body over the stored one: the minter of any NFT could replace or wipe what it had
        /// sold. Null when the rule passes.
        /// </summary>
        public static string? EvolutionNeedsAnEvolvingContract(Transaction tx, long height)
        {
            if (tx?.Data == null || height < Globals.EvolveRulesHeight || !ContractFunctionTypes.Contains(tx.TransactionType) || !JudgedRewriteType(tx, height)) return null;
            var payload = SmartContractDeployBinding.ReadPayload(tx.Data, height);
            if (payload.Function == null || !EvolutionFunctions.Contains(payload.Function) || string.IsNullOrEmpty(payload.ContractUID)) return null;
            var stored = SmartContractStateTrei.GetSmartContractState(payload.ContractUID);
            if (stored == null) return null; // the function's own rule refuses a contract that does not exist
            if (!StoredFeatures(stored.ContractData).Evolving)
                return NotEvolvingMessage;
            if (!HasEvolvingFeature(payload.Data))
                return "An evolution carries the contract's whole body, Evolving feature included.";
            return null;
        }

        /// <summary>
        /// Whether the rewrite rules (the vault code and vault-by-rewrite rules, the royalty and evolving rules) judge this
        /// transaction's type: from Globals.RewriteRuleTypesHeight only the types whose call VerifyTX's function dispatch
        /// checks (<see cref="VerifiedContractCallTypes"/>, the sender rule's set), every type below it. Another type's
        /// rewrite is never applied (a plain payment's Data), or is refused by its own rules (a vault creation runs Mint()
        /// only), so no stored or carried body is read for it.
        /// </summary>
        private static bool JudgedRewriteType(Transaction tx, long height) =>
            height < Globals.RewriteRuleTypesHeight || VerifiedContractCallTypes.Contains(tx.TransactionType);

        // ── A stored body's Royalty and Evolving features are read once ──────────────────────────────────────────

        /// <summary>The most stored bodies whose features are kept per generation (<see cref="TwoGenerationCache{TKey, TValue}"/>). (Tests lower it.)</summary>
        internal static int MaxStoredFeatureReads = 16_384;

        /// <summary>
        /// What <see cref="StoredFeatures"/> read, by the SHA-256 of the body. ReadAt: the chain height the code was handed
        /// while it was read (an evolving contract), or null when it was handed none. Budgeted: read within a budget
        /// (VerifiedXCore.Trillium.ContractReadScope open). Kept apart by RunLimited: whether each run was within
        /// ContractRunLimits.Contract (all but a block below Globals.ContractRunLimitsHeight), as the answers VBTCService keeps are.
        /// </summary>
        private static readonly VerifiedXCore.Utilities.TwoGenerationCache<(string Digest, bool RunLimited), (long? ReadAt, bool Budgeted, KeptRoyalty? Royalty, bool Evolving, VerifiedXCore.Trillium.ContractReadUnits Units)> _storedFeatureReads = new(16_384);

        /// <summary>Tests only: forgets every stored body's features and everything kept of a body's text.</summary>
        internal static void ForgetStoredFeatureReads()
        {
            _storedFeatureReads.Clear();
            _storedReads.Clear();
            _carriedEvolving.Clear();
            SmartContractMain.ForgetRefusedReads();
            _bodyFacts.Clear();
        }

        /// <summary>
        /// The Royalty feature and whether the Evolving feature is present, for a contract body kept in state, read by
        /// running it once and kept by the body's digest, so a stored body is not run again each time a rewrite naming
        /// its contract is judged. Kept only when the answer is the same on every node at every time: the code is timeless
        /// (<see cref="FeaturesAreTimeless"/>: no clock, random number, console or per-process table), the read finished (a
        /// read a limit stopped and code that cannot be read are answered as before, none and no, and never kept; a fault of
        /// this node is no answer, and is thrown on), and it was handed no height or is asked again at the height it was handed. An answer is taken only
        /// by a read held to no more than it was: while a transaction is judged under the read budget, one read within a
        /// budget, as a read without one could finish where that stops; one read with a limit on each run by a read with them, one read without
        /// by a read without; one that went past what a read may count, only in a block where that stops none (ContractReadBudget.Holds).
        /// Changes no verdict: it answers as a fresh read would.
        /// </summary>
        private static (KeptRoyalty? Royalty, bool Evolving) StoredFeatures(string? body)
        {
            if (string.IsNullOrEmpty(body)) return (null, false);
            var bodyDigest = BodyDigest(body);
            // A body whose only outside call is the clock (dateProc) gives the same features for the same clock: in a block
            // the block's time and the height it is handed, and it is kept by that clock too. At admission the clock is this
            // node's own, which moves between blocks: kept for the block's tip, a date passing before the next block left an
            // old answer, and read every time, each refused rewrite of such a body re-read it. It is kept for the second of
            // this node's clock it was read in, as the same read in that second would answer (a date it names falling inside
            // that second answers as of its start). Admission only: a block reads under its own clock, above.
            var timeless = FeaturesAreTimeless(body, bodyDigest);
            var clockOnly = !timeless && FeaturesAreClockOnly(body, bodyDigest);
            var digest = !clockOnly ? bodyDigest
                : ContractClock.IsSet ? $"{bodyDigest}|block|{ContractClock.BlockTime}|{ContractClock.HeightNow()}"
                : $"{bodyDigest}|now|{VerifiedXCore.Utilities.TimeUtil.GetTime()}|{ContractClock.HeightNow()}";
            var budgeted = VerifiedXCore.Trillium.ContractReadScope.IsOpen;
            var runLimited = !(ContractClock.BlockHeight is long judged && judged < Globals.ContractRunLimitsHeight);
            // From StoredReadOncePerBlockHeight a body whose answer is kept is read once in a block: a later read there takes
            // the answer the first gave (a failure's too), and runs and counts nothing.
            var onceKey = timeless || clockOnly ? FeaturesKey(digest) : null;
            if (onceKey != null && StoredReadOnce() && VerifiedXCore.Trillium.ContractReadWork.TryAnswered(onceKey, out var known)
                && known is ValueTuple<KeptRoyalty?, bool> answered)
                return answered;
            if (_storedFeatureReads.TryGet((digest, runLimited), out var kept)
                && (kept.ReadAt == null || kept.ReadAt == ContractClock.HeightNow())
                && (kept.Budgeted || !budgeted)
                && !(kept.Units.PastLimit && VerifiedXCore.Trillium.ContractReadBudget.Holds))
            {
                // What the read spent counts again, as a fresh read would (StoredBodyReadCountHeight): every node sums the same.
                CountStoredRead(kept.Units, onceKey, (kept.Royalty, kept.Evolving));
                return (kept.Royalty, kept.Evolving);
            }

            var mark = ContractClock.HeightMark;
            var heightBefore = ContractClock.HeightNow();
            SmartContractMain? decompiled;
            VerifiedXCore.Trillium.ContractReadUnits units = default;
            try { decompiled = SmartContractMain.GenerateSmartContractInMemory(body, out units); }
            catch (Exception ex) when (ex is not VerifiedXCore.Data.NodeStateFaultException)
            {
                CountStoredRead(units, onceKey, ((KeptRoyalty?)null, false), ofTheCode: !VerifiedXCore.Data.StateData.IsNodeLocalFault(ex)); // the work a failed read spent counts too
                return (null, false);
            }
            var answer = (ComparedRoyalty(RoyaltyIn(decompiled)), Evolves(decompiled));
            CountStoredRead(units, onceKey, answer);

            var readAt = ContractClock.HeightHandedSince(mark);
            if ((timeless || clockOnly) && (readAt == null || (readAt == heightBefore && ContractClock.HeightNow() == heightBefore)))
            {
                _storedFeatureReads.Capacity = MaxStoredFeatureReads;
                _storedFeatureReads.Set((digest, runLimited), (readAt, budgeted, answer.Item1, answer.Item2, units));
            }
            return answer;
        }

        // ── What earlier reads of stored code told, for a look that reads none ──────────────────────────────────

        /// <summary>
        /// What the last counted read of a stored body gave, by the key a block counts it under (<see cref="CountStoredRead"/>): its units
        /// and its answer, a failed read's too. Only a producer's look at a waiting transaction asks here (ProposalPrecheck): no rule
        /// takes an answer from it.
        /// </summary>
        private static readonly VerifiedXCore.Utilities.TwoGenerationCache<string, (VerifiedXCore.Trillium.ContractReadUnits Units, object? Answer)> _storedReads = new(16_384, StringComparer.Ordinal);

        /// <summary>The key a block keeps the features of a stored body under (<see cref="CountStoredRead"/>).</summary>
        private static string FeaturesKey(string bodyDigest) => "features|" + bodyDigest;

        /// <summary>
        /// Whether a body some transaction carried has the Evolving feature, by its digest: an owner's Update() was read before it was mined, so
        /// this node can tell of the code it stored without reading it again (<see cref="KnownEvolving"/>).
        /// </summary>
        private static readonly VerifiedXCore.Utilities.TwoGenerationCache<string, bool> _carriedEvolving = new(16_384, StringComparer.Ordinal);

        internal static void NoteCarriedRead(string digest, SmartContractMain? read) => _carriedEvolving.Set(digest, Evolves(read));

        private static bool Evolves(SmartContractMain? read) => read?.Features?.Any(f => f != null && f.FeatureName == FeatureName.Evolving) == true;

        /// <summary>The digest of the code stored for the contract <paramref name="uid"/>, empty when it has none; null when there is no such contract.</summary>
        internal static string? StoredCode(string? uid) =>
            string.IsNullOrEmpty(uid) || SmartContractStateTrei.GetSmartContractHeader(uid) is not { } contract ? null
            : contract.ContractData is { Length: > 0 } code ? BodyDigest(code) : "";

        /// <summary><see cref="StoredCode"/>, empty also when there is no such contract.</summary>
        internal static string StoredCodeDigest(string? uid) => StoredCode(uid) ?? "";

        /// <summary>Whether this node knows of the code with this digest that every read of it is alike whenever it runs.</summary>
        private static bool AlwaysReadsAlike(string digest) =>
            _bodyFacts.TryGet(digest, out var facts) && facts.Fault == null
            && (facts.NeverRuns || (facts.NotTimelessWithConversions == null && !facts.TakesHeight));

        /// <summary>
        /// Whether the code with this digest has the Evolving feature, by an earlier read of it, stored or carried (no code has none); null
        /// where this node has read neither, or the code can answer otherwise later.
        /// </summary>
        private static bool? KnownEvolving(string digest) =>
            digest.Length == 0 ? false
            : KnownRead(digest, FeaturesKey(digest))?.Answer is ValueTuple<KeptRoyalty?, bool> stored ? stored.Item2
            : AlwaysReadsAlike(digest) && _carriedEvolving.TryGet(digest, out var carried) ? carried : null;

        /// <summary>
        /// The last counted read, kept under <paramref name="key"/>, of the code with this digest, where every read of it is alike whenever
        /// it runs; null where this node has read neither the code nor its text, or the code can answer otherwise later.
        /// </summary>
        private static (VerifiedXCore.Trillium.ContractReadUnits Units, object? Answer)? KnownRead(string digest, string key) =>
            AlwaysReadsAlike(digest) && _storedReads.TryGet(key, out var read) ? read : null;

        /// <summary>
        /// For a producer's look that reads no code: why <see cref="EvolutionNeedsAnEvolvingContract"/> refuses <paramref name="tx"/>, whose
        /// payload names <paramref name="function"/> and a contract with the stored code <paramref name="digest"/> (<see cref="StoredCode"/>), when
        /// that code is known to have no Evolving feature; else null, and the full check tells.
        /// </summary>
        internal static string? KnownEvolutionRefusal(Transaction tx, string? function, string digest, long height) =>
            height >= Globals.EvolveRulesHeight && function != null && EvolutionFunctions.Contains(function)
            && ContractFunctionTypes.Contains(tx.TransactionType) && JudgedRewriteType(tx, height)
            && KnownEvolving(digest) == false ? NotEvolvingMessage : null;

        /// <summary>
        /// For a producer's look that reads no code: why <paramref name="tx"/>, whose own bodies count <paramref name="carried"/> units, fits no
        /// block beside the stored code <paramref name="digest"/> of the contract <paramref name="uid"/> its payload names
        /// (<see cref="BlockReadRefusal"/>), by what earlier reads of that code counted. What is not known counts nothing: null then
        /// says only that the full check tells.
        /// </summary>
        internal static string? KnownReadRefusal(Transaction tx, string? function, string uid, string digest, long carried, long height)
        {
            if (height < Globals.ContractBlockReadBudgetHeight || height < Globals.StoredBodyReadCountHeight || height < Globals.StoredReadOncePerBlockHeight
                || tx.TransactionType == TransactionType.NFT_SALE) return null;
            var text = height >= Globals.ContractTextReadCountHeight;
            long Counted(string key) => KnownRead(digest, key)?.Units.Counted(text) ?? 0;
            var units = carried;
            if (height >= Globals.VbtcV1RetirementHeight && !(function != null && VbtcV1OnlyFunctions.Contains(function)) && !WatchedVaultNeedsNoV1Read(tx, uid, height))
                // Code that is not timeless is only parsed for the V1 check (CountParsedOnly): its text tells what that counts.
                units = VerifiedXCore.Trillium.ContractReadWork.Add(units, height >= Globals.PathAuditRulesHeight && _bodyFacts.TryGet(digest, out var facts) && facts is { Fault: null, NotTimeless: not null }
                    ? new VerifiedXCore.Trillium.ContractReadUnits(0, facts.TextUnits).Counted(text) : Counted(V1ReadKey(digest)));
            if (CarriedReadOverAdmissionRoom(units, height) is { } over) return over;
            if (function == null || !ContractRewritingFunctions.Contains(function) || !JudgedRewriteType(tx, height)) return null;
            units = VerifiedXCore.Trillium.ContractReadWork.Add(units, Counted(FeaturesKey(digest)));
            if (CarriedReadOverAdmissionRoom(units, height) is not { } rewriteOver) return null;
            // A rewrite to the very code that is stored has none of it read for its royalty (RoyaltyUnchangedByRewrite).
            return (height >= Globals.EvolveRulesHeight && EvolutionFunctions.Contains(function))
                || (height >= Globals.RoyaltyRewriteRulesHeight && BodyDigest(SmartContractDeployBinding.ReadPayload(tx.Data, height).Data ?? "") != digest) ? rewriteOver : null;
        }

        /// <summary>Whether a contract body decompiles with the Evolving feature. Throws nothing but a fault of this node (NodeStateFaultException).</summary>
        private static bool HasEvolvingFeature(string? body)
        {
            if (string.IsNullOrEmpty(body)) return false;
            try
            {
                return Evolves(SmartContractMain.ReadCarriedInMemory(body));
            }
            catch (Exception ex) when (ex is not VerifiedXCore.Data.NodeStateFaultException) { return false; }
        }

        /// <summary>
        /// A Royalty feature as the rewrite rule compares it and keeps it: the amount, the SHA-256 of the pay-to address's
        /// UTF-16 code units (two addresses are equal exactly when these are), and the address cut to what a message shows.
        /// The address is the contract's own text, of any length: kept whole, each body kept with its features could hold
        /// megabytes.
        /// </summary>
        private readonly record struct KeptRoyalty(decimal Amount, string PayToDigest, string PayToShown);

        /// <summary>The most characters of a pay-to address a refusal shows.</summary>
        private const int ShownPayToChars = 64;

        private static KeptRoyalty? ComparedRoyalty((decimal Amount, string PayTo)? royalty)
        {
            if (royalty == null) return null;
            var payTo = royalty.Value.PayTo ?? "";
            var digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Runtime.InteropServices.MemoryMarshal.AsBytes(payTo.AsSpan())));
            var cut = ShownPayToChars - (payTo.Length > ShownPayToChars && char.IsHighSurrogate(payTo[ShownPayToChars - 1]) ? 1 : 0);
            return new KeptRoyalty(royalty.Value.Amount, digest, payTo.Length > ShownPayToChars ? payTo[..cut] + "..." : payTo);
        }

        private static string Describe(KeptRoyalty? r) => r == null ? "none" : $"{r.Value.Amount} to {r.Value.PayToShown}";

        /// <summary>The Royalty feature (amount, pay-to) a contract body decompiles to, or null when it has none. Throws nothing but a fault of this node (NodeStateFaultException).</summary>
        public static (decimal Amount, string PayTo)? RoyaltyOf(string? body)
        {
            if (string.IsNullOrEmpty(body)) return null;
            try
            {
                return RoyaltyIn(SmartContractMain.ReadCarriedInMemory(body));
            }
            catch (Exception ex) when (ex is not VerifiedXCore.Data.NodeStateFaultException) { return null; }
        }

        /// <summary>The Royalty feature (amount, pay-to) of a decompiled contract, or null when it has none. Never throws.</summary>
        private static (decimal Amount, string PayTo)? RoyaltyIn(SmartContractMain? scMain)
        {
            try
            {
                var feat = scMain?.Features?.FirstOrDefault(f => f != null && f.FeatureName == FeatureName.Royalty);
                if (feat == null) return null;
                var rf = feat.FeatureFeatures as RoyaltyFeature;
                if (rf == null)
                {
                    try { rf = Newtonsoft.Json.JsonConvert.DeserializeObject<RoyaltyFeature>(feat.FeatureFeatures?.ToString() ?? ""); } catch { }
                }
                return rf == null ? null : (rf.RoyaltyAmount, rf.RoyaltyPayToAddress ?? "");
            }
            catch { return null; }
        }

        // ── vBTC V2 vault transaction size ─────────────────────────────────────────────────────────────────────

        public const int DefaultMaxTxSizeBytes = 30 * 1024;

        /// <summary>
        /// The size cap for a transaction mined at <paramref name="height"/>: Globals.MaxVbtcVaultTxSizeBytes from
        /// Globals.VbtcVaultTxSizeHeight for a vault creation, or for a Transfer() of an on-chain vault that carries the
        /// vault's stored code exactly (the only body VaultCodeUnchanged admits, so no transfer outgrows its vault's
        /// creation); 30 KB for everything else. A creation's body is judged by the creation rules that follow the size
        /// check (NEW-26 attestation, decompile), so a large creation that is not a valid vault is still refused.
        /// </summary>
        public static int MaxTxSizeBytes(Transaction tx, long height)
        {
            if (tx == null || height < Globals.VbtcVaultTxSizeHeight)
                return DefaultMaxTxSizeBytes;
            if (tx.TransactionType == TransactionType.VBTC_V2_CONTRACT_CREATE)
                return Globals.MaxVbtcVaultTxSizeBytes;
            // Vault transfers go out as TKNZ_TX (wallet and raw routes); the generic NFT transfer path (NFT_TX) can carry one too.
            if ((tx.TransactionType != TransactionType.TKNZ_TX && tx.TransactionType != TransactionType.NFT_TX) || tx.Data == null)
                return DefaultMaxTxSizeBytes;
            try
            {
                var payload = SmartContractDeployBinding.ReadPayload(tx.Data, height);
                if (payload.Function != "Transfer()" || string.IsNullOrEmpty(payload.ContractUID) || string.IsNullOrEmpty(payload.Data))
                    return DefaultMaxTxSizeBytes;
                var stored = SmartContractStateTrei.GetSmartContractState(payload.ContractUID);
                if (stored == null || !string.Equals(payload.Data, stored.ContractData, StringComparison.Ordinal) || !VBTCService.IsVbtcV2Contract(stored))
                    return DefaultMaxTxSizeBytes;
                return Globals.MaxVbtcVaultTxSizeBytes;
            }
            catch { return DefaultMaxTxSizeBytes; }
        }

        // ── NEW-27: whitelisted transactions ───────────────────────────────────────────────────────────────────

        /// <summary>
        /// Whether a transaction on the bad-transaction whitelist (Globals.BadTxList / BadNFTTxList) skips validation here.
        /// VerifyTX and the per-block debit guard used to skip every check for ANY transaction whose carried Hash was listed.
        /// Nothing binds a carried hash to the content (the merkle root is built from the stored hashes), so any content
        /// carrying a listed hash verified, at admission and in blocks - e.g. a victim's balance sent to an attacker, unsigned.
        /// An entry (added by an operator on this node) is now honoured only in block validation, never at admission or
        /// proposal, and only for the content its hash commits to.
        /// </summary>
        public static bool IsHonoredWhitelistEntry(Transaction? tx, long? blockHeight)
        {
            if (tx == null || string.IsNullOrEmpty(tx.Hash) || blockHeight == null) return false;
            // Historical mainnet transactions (owner decision): the fixed list, each bound to its own block height and content.
            if (HistoricalTransactionExceptions.IsAccepted(tx, blockHeight)) return true;
            bool listed;
            try { listed = Globals.BadTxList.Contains(tx.Hash) || Globals.BadNFTTxList.Contains(tx.Hash); }
            catch { listed = false; } // the lists are edited from the console
            if (!listed) return false;
            try { return tx.GetHash() == tx.Hash; } catch { return false; }
        }

        // ── NEW-26: a vBTC V2 deposit address is the validators' FROST key ──────────────────────────────────────

        /// <summary>
        /// Why the contract a vault is linked to is not taken, or null: it is named by an id. A block is judged by it from
        /// Globals.ContractTextBoundHeight; the wallet's creation routes ask it at any height, before they write anything.
        /// </summary>
        public static string? LinkedContractRefusal(string? linkedContractUID) =>
            linkedContractUID?.Length > VerifiedXCore.Bitcoin.FROST.Models.FrostPeerKeyBackup.MaxIdChars
                ? $"A vBTC V2 vault's linked contract is named by its id, at most {VerifiedXCore.Bitcoin.FROST.Models.FrostPeerKeyBackup.MaxIdChars} characters."
                : null;

        /// <summary>
        /// From Globals.VbtcV2DkgAttestationHeight, a contract creation whose body carries a TokenizationV2 feature must
        /// bind its DepositAddress to its FROST group key and carry validator attestations of the DKG
        /// (FrostDkgAttestation.Validate). The eligible validators are derived from committed blocks up to height - 1.
        /// </summary>
        public static string? VbtcV2DkgAttestation(Transaction tx, long height)
        {
            if (height < Globals.VbtcV2DkgAttestationHeight) return null;
            var uid = CreatedContractUid(tx, height);
            if (uid == null) return null;
            var payload = SmartContractDeployBinding.ReadPayload(tx.Data, height);
            // Whether this creation makes a vault is asked of the body's code. Code that is not timeless can answer no
            // today and yes to a node that validates this block later (which would then refuse a block the network
            // accepted and never sync past it), so from Globals.PathAuditRulesHeight it is not asked at all: such a
            // body is never a vault to any reader (VBTCService.IsVbtcV2Contract), and the creation type that must
            // make one is refused.
            if (height >= Globals.PathAuditRulesHeight && NotTimelessBecause(payload.Data) is { } notTimeless)
                return tx.TransactionType == TransactionType.VBTC_V2_CONTRACT_CREATE
                    ? $"A vBTC V2 vault's contract code must read the same on every node at every time: {notTimeless}."
                    : null;
            var bindingError = SmartContractDeployBinding.Validate(payload.Data, uid, tx.FromAddress, isTokenDeploy: payload.Function == "TokenDeploy()", out var decompiled);
            if (bindingError != null) return bindingError;
            // Every reader of a vault's TokenizationV2 data decompiles the body, so a body that does not decompile is never a
            // vault; after activation the vBTC V2 creation type must still carry one that does.
            if (decompiled == null)
                return tx.TransactionType == TransactionType.VBTC_V2_CONTRACT_CREATE ? "vBTC V2 contract body could not be decompiled." : null;
            var v2 = decompiled.Features?.Where(f => f != null && f.FeatureName == FeatureName.TokenizationV2).ToList();
            if (v2 == null || v2.Count == 0) return null;
            if (v2.Count > 1) return "A contract may carry only one TokenizationV2 feature.";
            // A vault's contract is its TokenizationV2 data and nothing that could make it read differently later
            // or on another node (see VaultCodeIsPlain).
            if (height >= Globals.PathAuditRulesHeight)
            {
                if (decompiled.Features!.Count(f => f != null) != 1)
                    return "A vBTC V2 vault's contract carries the TokenizationV2 feature and no other.";
            }
            var reuseError = VaultUidIsNew(tx, uid, height);
            if (reuseError != null) return reuseError;
            // From the recording height a vault is a contract made with Mint(), whose deposit script the chain then
            // watches. One made as a token would be a vault the chain does not watch, left to the earlier rules.
            if (payload.Function == "TokenDeploy()" && VerifiedXCore.Bitcoin.Attestation.BtcAttestRules.Recording(height))
                return "A vBTC V2 vault is created with Mint(), not deployed as a token.";
            VerifiedXCore.Models.SmartContracts.TokenizationV2Feature? feature;
            try
            {
                feature = v2[0].FeatureFeatures as VerifiedXCore.Models.SmartContracts.TokenizationV2Feature
                    ?? Newtonsoft.Json.JsonConvert.DeserializeObject<VerifiedXCore.Models.SmartContracts.TokenizationV2Feature>(v2[0].FeatureFeatures?.ToString() ?? "");
            }
            catch { feature = null; }
            // The height the key ceremony's proof names is read by the vault's signers; nothing checked it, and one in
            // the future made every signer of the vault fail on its withdrawals (second path audit, 14 October 2026).
            if (height >= Globals.PathAuditRulesHeight && feature != null && (feature.ProofBlockHeight < 0 || feature.ProofBlockHeight > height))
                return "A vBTC V2 vault's ProofBlockHeight is a block that exists: not after the block that creates the vault.";
            // A deposit script belongs to one vault. A second vault carrying a watched vault's address would get no
            // coins of its own and would not be watched, so it would fall to the earlier rules, which read its
            // deposit from that address: the other vault's Bitcoin. (The key ceremony makes such an address
            // unreachable for an honest set of validators; this does not depend on that.)
            if (VerifiedXCore.Bitcoin.Attestation.BtcCanonicalWithdrawal.TryDestinationScript(feature?.DepositAddress, out var depositScript)
                && VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.ScriptRow(depositScript) is { } taken && taken.SmartContractUID != uid)
                return $"This deposit address already belongs to vault {taken.SmartContractUID}.";
            var ceremonyError = VerifiedXCore.Bitcoin.FROST.FrostDkgAttestation.Validate(feature, uid, tx.FromAddress,
                () => ValidatorBond.CeremonyEligible(VBTCValidatorRegistry.GetActiveValidatorsAt(height - 1), height), // active, funded now, and (from the bond height) a stake locked for two days
                requireKeyPackageHash: height >= Globals.PathAuditRulesHeight, // every participant finished with the same key package
                // An S3C vault's few attesting validators prove they hold its key: otherwise they could name any Taproot
                // address as theirs (fourth review, round 11).
                requireKeyPossession: height >= Globals.PathAuditRulesHeight && feature?.IsS3C == true,
                pair: VerifiedXCore.Bitcoin.FROST.FrostDkgAttestation.PairActive(height), // from its height a public key signs at exactly 55%
                judgedAt: height); // from SeatRolesHeight a public ceremony's participants are the seats
            if (ceremonyError != null) return ceremonyError;
            // What every node keeps of a vault is as long as its key ceremony writes it, and the contract it is linked to is
            // named by an id.
            if (VerifiedXCore.Bitcoin.FROST.FrostDkgAttestation.CreationTextRefusal(feature!.DKGProof, feature.ValidatorAddressesSnapshot, height) is { } textRefusal)
                return textRefusal;
            if (height >= Globals.ContractTextBoundHeight && LinkedContractRefusal(feature.LinkedContractUID) is { } linkRefusal)
                return linkRefusal;
            // A public vault's key never needs (nearly) all of its holders: at all of them any one could freeze its
            // Bitcoin for good, and the new key that would replace it must be swept by that same key. The creator chose
            // the threshold and could sell the vault's vBTC before anyone noticed (fourth review). The bound is a
            // re-key's: 67%, never all.
            if (height >= Globals.PathAuditRulesHeight && feature != null && !feature.IsS3C
                && VerifiedXCore.Bitcoin.FROST.FrostDkgAttestation.ParseProof(feature.DKGProof) is { } proof
                && proof.Threshold > VerifiedXCore.Bitcoin.FROST.FrostDkgAttestation.RekeyThreshold(proof.Participants?.Count ?? 0))
                return $"A public vault's key signs with at most {VerifiedXCore.Bitcoin.FROST.FrostDkgAttestation.RekeyThreshold(proof.Participants?.Count ?? 0)} of its {proof.Participants?.Count ?? 0} holders; this one needs {proof.Threshold}.";
            // ... and from BridgeVaultKeyFloorHeight with no fewer: a public vault can back vBTC.b, which the Base contract
            // mints only on two thirds of its validators, and a key a bare majority signs with was the weakest in the bridge.
            // From VaultKeyPairHeight the exact 55% above takes its place.
            if (VerifiedXCore.Bitcoin.FROST.FrostDkgAttestation.KeyFloorActive(height) && !VerifiedXCore.Bitcoin.FROST.FrostDkgAttestation.PairActive(height)
                && feature != null && !feature.IsS3C
                && VerifiedXCore.Bitcoin.FROST.FrostDkgAttestation.ParseProof(feature.DKGProof) is { } floorProof
                && floorProof.Threshold < VerifiedXCore.Bitcoin.FROST.FrostDkgAttestation.RekeyThreshold(floorProof.Participants?.Count ?? 0))
                return $"A public vault's key signs with {VerifiedXCore.Bitcoin.FROST.FrostDkgAttestation.RekeyThreshold(floorProof.Participants?.Count ?? 0)} of its {floorProof.Participants?.Count ?? 0} holders; this one signs with {floorProof.Threshold}.";
            return null;
        }

        // ── A vault's contract reads the same on every node, at every time ───────────────────────────────────────

        /// <summary>The language built-in that reads the node's clock. Evolving NFTs use it; a vault may not.</summary>
        public const string ClockBuiltin = "dateProc";

        /// <summary>
        /// The language built-ins whose result depends on nothing but their arguments. Every other built-in reads or
        /// keeps something outside the code: the clock (dateProc), a random number (rand, and createSig's nonce), the
        /// console (input), or a table that lives as long as the process does (send, whose second call with the same
        /// key throws, so a body using it is read once per process and never again).
        /// </summary>
        public static readonly string[] PureBuiltins = { "print", "getMethods", "getProperties", "getTokenDetails", "getVotingRules", "validateSig" };

        /// <summary>
        /// Whether a contract body's code gives the same result whenever and wherever it runs: it parses, it has no
        /// do-while loop, and every function it calls is one it declares itself or one of
        /// <see cref="PureBuiltins"/>. An allow-list: a built-in this node does not know to be pure is not allowed.
        /// Decided from the text alone, so it is the same on every node at every time. Throws only where a fault of this node leaves
        /// no answer (<see cref="FactsOf"/>).
        /// </summary>
        public static bool ContractCodeIsTimeless(string? body) => NotTimelessBecause(body) == null;

        /// <summary>
        /// <see cref="ContractCodeIsTimeless(string?)"/> for a caller that keeps what it makes of the answer: with a <paramref name="fault"/> of
        /// this node while it read the text for itself (its disk, its memory) the "no" says nothing of the code, and is not to be kept.
        /// </summary>
        internal static bool ContractCodeIsTimeless(string? body, out Exception? fault, string? digest = null)
        {
            fault = null;
            if (string.IsNullOrEmpty(body)) return false;
            var facts = FactsOf(body, digest);
            fault = facts.Fault;
            return facts.NotTimeless == null;
        }

        /// <summary>
        /// As <see cref="NotTimelessBecause"/>, for a caller that settles by it what a contract is: a text that could not be read is read
        /// again, three times in all, also when that is what is kept of it. A reason without a <paramref name="fault"/> is then the text's
        /// own, on every node alike, and not one failure of this node: with one in any of the reads, a text still not read has it.
        /// </summary>
        internal static string? NotTimelessBecauseReadAgain(string body, out Exception? fault)
        {
            var facts = FactsOrFault(body);
            fault = facts.Fault;
            for (var more = 2; more > 0 && facts.NotTimeless == CannotBeRead; more--)
            {
                facts = ParseFacts(body, again: true);
                if (facts.Fault == null) _bodyFacts.Set(BodyDigest(body), facts);
                fault ??= facts.Fault;
            }
            if (facts.NotTimeless != CannotBeRead) fault = null;
            return facts.NotTimeless;
        }

        /// <summary><see cref="ContractCodeIsTimeless(string?)"/> for a body whose digest (<see cref="BodyDigest"/>) the caller has.</summary>
        public static bool ContractCodeIsTimeless(string? body, string digest) => !string.IsNullOrEmpty(body) && FactsOf(body, digest).NotTimeless == null;

        /// <summary>
        /// The reason <see cref="NotTimelessBecause"/> gives when reading the text itself failed (it does not unpack, or the
        /// parse threw): unlike the others it says nothing of what the code is, and may come of a fault of this node.
        /// </summary>
        internal const string CannotBeRead = "it cannot be read";

        /// <summary>Why a body's code is not timeless; null when it is.</summary>
        public static string? NotTimelessBecause(string? body) => string.IsNullOrEmpty(body) ? "it is empty" : FactsOf(body).NotTimeless;

        /// <summary>
        /// The SHA-256 of a body's text, in upper-case hex: the key the timeless verdicts and the stored features are kept by. A lack of this node's
        /// memory is noted here: its readers ask for it before they read the code, and some answer "no such feature" for whatever fails.
        /// </summary>
        public static string BodyDigest(string body)
        {
            try
            {
                BodyDigestForTests?.Invoke();
                return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(body)));
            }
            catch (OutOfMemoryException ex) { VerifiedXCore.Data.StateData.IsOutOfMemory(ex); throw; }
        }

        /// <summary>Tests only: runs as a body's digest is worked out.</summary>
        internal static Action? BodyDigestForTests;

        /// <summary>
        /// What a body's text says by itself, with nothing run: why its code is not timeless (null when it is), the same with
        /// the type conversions taken as pure too, and the same with the clock (dateProc) also allowed; and the units its
        /// length (<see cref="VerifiedXCore.Trillium.ContractReadWork.TextUnits"/>) and parsing it (<see cref="ParseUnits"/>) cost each read. NeverRuns: it is no code,
        /// or code that does not parse, so every read of it fails. TakesHeight: it declares the function its readers hand the chain's
        /// height to (an evolving contract's).
        /// </summary>
        private sealed record BodyFacts(string? NotTimeless, string? NotTimelessWithConversions, string? NotClockOnly, long TextUnits, bool NeverRuns = false, bool TakesHeight = false)
        {
            /// <summary>What went wrong on this node (its disk, its memory) while it read the text: these are then no facts of the body, and are not kept.</summary>
            public Exception? Fault { get; init; }
        }

        /// <summary>
        /// The facts of each body, by its digest. Decided from the text alone, so the same for the same text on every node at
        /// every time; each caller (a vault check, a legacy vBTC check, a rewrite's royalty) parsed the body again, also for a
        /// stranger's refused call.
        /// </summary>
        private static readonly VerifiedXCore.Utilities.TwoGenerationCache<string, BodyFacts> _bodyFacts = new(16_384, StringComparer.Ordinal);

        /// <summary>The units a body's length and parsing it cost each read of it (<see cref="VerifiedXCore.Trillium.ContractReadUnits"/>); 0 for none.</summary>
        internal static long BodyTextUnits(string? body, string? digest = null) => string.IsNullOrEmpty(body) ? 0 : FactsOf(body, digest).TextUnits;
        /// <summary>Bodies parsed for a timeless verdict on this thread (tests).</summary>
        [ThreadStatic] internal static long TimelessParses;

        /// <summary>
        /// The language's type conversions, written as one-argument calls (string(x), int(x), bool(x), any(x)): each reads
        /// nothing but its argument. Evolving contracts the node writes use string(). Not counted as pure for
        /// <see cref="ContractCodeIsTimeless"/>, whose answer the vault and legacy-vBTC checks depend on.
        /// </summary>
        private static readonly string[] TypeConversions = { "any", "bool", "int", "string" };

        /// <summary>
        /// Whether reading a body gives the same features whenever and wherever it runs, for <see cref="StoredFeatures"/>:
        /// as <see cref="ContractCodeIsTimeless"/>, with the type conversions taken as pure too. Changes no verdict.
        /// </summary>
        private static bool FeaturesAreTimeless(string body, string? digest = null) => FactsOf(body, digest).NotTimelessWithConversions == null;

        /// <summary>As <see cref="FeaturesAreTimeless"/>, with the clock (dateProc) as the one outside call allowed.</summary>
        private static bool FeaturesAreClockOnly(string body, string? digest = null) => FactsOf(body, digest).NotClockOnly == null;

        /// <summary>
        /// What the answer of reading <paramref name="body"/> outside a block depends on besides the code: nothing for code that
        /// never runs, the chain height <paramref name="tip"/> for timeless code, that and this node's clock (to the second) for
        /// code whose one outside call is the clock. Null when it may depend on more.
        /// </summary>
        internal static string? ReadDependsOn(string body, string digest, long tip)
        {
            if (string.IsNullOrEmpty(body)) return null;
            var facts = FactsOf(body, digest);
            return facts.NeverRuns ? "" : facts.NotTimelessWithConversions == null ? $"{tip}" : facts.NotClockOnly == null ? $"{tip}|{TimeUtil.GetTime()}" : null;
        }

        /// <summary>
        /// Whether a read of <paramref name="body"/> can answer otherwise later than it does now, or cost more: its code reads the
        /// clock or anything else outside it, or is handed the chain's height.
        /// </summary>
        private static bool CodeCanChange(string body) => FactsOf(body) is { NeverRuns: false } facts && (facts.NotTimelessWithConversions != null || facts.TakesHeight);

        /// <summary><see cref="CodeCanChange"/> for who keeps an answer of <paramref name="body"/>: also where a fault of this node left it open. No code always reads alike.</summary>
        internal static bool CanAnswerOtherwiseLater(string? body) => !string.IsNullOrEmpty(body) && (FactsOf(body).Fault != null || CodeCanChange(body));

        /// <summary>Whether a read of a body <paramref name="tx"/> carries can answer otherwise later, or cost more (<see cref="CodeCanChange"/>).</summary>
        internal static bool CarriesCodeThatCanChange(Transaction tx) => CarriedContractBodies(tx.Data).Any(CodeCanChange);

        /// <summary>
        /// Whether judging <paramref name="tx"/> at <paramref name="height"/> runs code whose answer can change
        /// (<see cref="CodeCanChange"/>): a body it carries, or the stored one of the contract it names where its call has that run
        /// (a sale, a rewrite, an evolution, and the V1 check, which runs timeless code only). Then a producer may refuse what it
        /// accepted before, at no fault of the rules that need no code (PoolContractReads). Nothing is run to tell.
        /// </summary>
        internal static bool ReadsCodeThatCanChange(Transaction tx, long height)
        {
            if (tx?.Data == null) return false;
            try
            {
                if (CarriesCodeThatCanChange(tx)) return true;
                var payload = SmartContractDeployBinding.ReadPayload(tx.Data, height);
                if (string.IsNullOrEmpty(payload.ContractUID)
                    || SmartContractStateTrei.GetSmartContractHeader(payload.ContractUID) is not { ContractData: { Length: > 0 } stored } || !CodeCanChange(stored)) return false;
                return tx.TransactionType == TransactionType.NFT_SALE || ContractCodeIsTimeless(stored)
                    || (payload.Function != null && (ContractRewritingFunctions.Contains(payload.Function) || EvolutionFunctions.Contains(payload.Function)));
            }
            catch { return true; }
        }

        /// <summary>
        /// The facts of a body, for a caller that takes them as what the code is or costs. A fault of this node while it read the text
        /// (<see cref="BodyFacts.Fault"/>) leaves none. The text is then read again, three times in all, and where a transaction is judged
        /// or a block applied a fault that lasts is thrown (NodeStateFaultException): nothing is judged or stored by it, and it is asked
        /// again. A read this node makes for itself is answered "it cannot be read", and nothing is kept of that.
        /// </summary>
        private static BodyFacts FactsOf(string body, string? digest = null)
        {
            digest ??= BodyDigest(body);
            var facts = FactsOrFault(body, digest);
            if (facts.Fault is not { } first || !VerifiedXCore.Trillium.ContractReadScope.ReadsForTheChain || !TextFaultIsThisNodes(first, body)) return facts;
            for (var more = 2; more > 0 && facts.Fault != null; more--) facts = FactsOrFault(body, digest);
            return facts.Fault is { } fault ? throw CodeNotRead(fault) : facts;
        }

        /// <summary>
        /// Unpacks or parses contract code (<paramref name="code"/>: a body, or its text when not <paramref name="packed"/>) for whoever runs
        /// it or looks into it, by the rule of <see cref="FactsOf"/>: with a fault of this node it is done again, three times in all, and one
        /// that lasts is thrown as NodeStateFaultException where a transaction is judged or a block applied. That stands however the caller
        /// answers for the throw: judgement and apply notice it (NodeStateFaultException.Watch). Anything else is thrown as it is.
        /// <paramref name="of"/>: the text of the contract it is read for, where <paramref name="code"/> is not that text itself; its length
        /// is what tells a lack of memory of this node (<see cref="TextFaultIsThisNodes"/>).
        /// </summary>
        internal static T ReadText<T>(string code, bool packed, Func<T> read, string? of = null)
        {
            for (var tries = 1; ; tries++)
                try
                {
                    ReadTextForTests?.Invoke(code);
                    return read();
                }
                catch (Exception ex) when (ex is not VerifiedXCore.Data.NodeStateFaultException && VerifiedXCore.Trillium.ContractReadScope.ReadsForTheChain
                    && (of == null ? TextFaultIsThisNodes(ex, code, packed) : TextFaultIsThisNodes(ex, of, packed: false)))
                {
                    if (tries >= 3) throw CodeNotRead(ex);
                }
        }

        /// <summary>
        /// The text <paramref name="body"/> unpacks to, for each of its readers after the contract-body rule. Data found faulty before in the
        /// block, or the judgement at admission, open on this flow is not unpacked again (ContractReadWork.KeepFaultyPacked): it fails
        /// as it did. The rule itself does not ask: it goes no further than a body's most characters, and data that is longer and faulty past
        /// that is refused by it, not passed over. <paramref name="packed"/>: the packed data, from a reader that has decoded it.
        /// </summary>
        internal static string UnpackedText(string body, byte[]? packed = null)
        {
            if (VerifiedXCore.Trillium.ContractReadWork.FaultOfPacked(body) is { } fault) throw new System.IO.InvalidDataException(fault);
            try { return System.Text.Encoding.Unicode.GetString(SmartContractUtility.Decompress(packed ?? Convert.FromBase64String(body))); }
            catch (System.IO.InvalidDataException ex)
            {
                VerifiedXCore.Trillium.ContractReadWork.KeepFaultyPacked(body, ex.Message);
                throw;
            }
        }

        /// <summary>Tests only: runs as <see cref="ReadText"/> is about to read a contract's code, with the code.</summary>
        internal static Action<string>? ReadTextForTests;

        internal static VerifiedXCore.Data.NodeStateFaultException CodeNotRead(Exception fault) =>
            new($"This node could not read a contract's code: {fault.Message}", fault);

        /// <summary><see cref="FactsOf"/> after one read of the text, for a caller that looks for the fault itself.</summary>
        private static BodyFacts FactsOrFault(string body, string? digest = null)
        {
            digest ??= BodyDigest(body);
            if (_bodyFacts.TryGet(digest, out var kept)) return kept;
            using var place = VerifiedXCore.Trillium.ContractRequestReads.Place(); // for a request: a few are parsed at a time
            if (place != null && _bodyFacts.TryGet(digest, out kept)) return kept; // parsed while it waited
            var facts = ParseFacts(body);
            if (facts.Fault == null) _bodyFacts.Set(digest, facts);
            VerifiedXCore.Trillium.ContractReadWork.NoteSpent(facts.TextUnits); // this node's own measure: kept, it costs nothing again
            return facts;
        }

        /// <summary>Tests only: runs as a body's text is read for its facts (a fault of this node while reading it).</summary>
        internal static Action<string>? ParseFactsForTests;

        /// <summary><paramref name="again"/>: the text is unpacked again also where it was found not to unpack (<see cref="UnpackedText"/>).</summary>
        private static BodyFacts ParseFacts(string body, bool again = false)
        {
            TimelessParses++;
            byte[]? packed = null;
            long? textUnits = null;
            BodyFacts All(string why, bool neverRuns = true) =>
                new(why, why, why, textUnits ?? VerifiedXCore.Trillium.ContractReadWork.UnpackUnits(packed, SmartContractUtility.MaxDecompressedContractBytes), neverRuns);
            try
            {
                ParseFactsForTests?.Invoke(body);
                packed = Convert.FromBase64String(body);
                var text = again ? System.Text.Encoding.Unicode.GetString(SmartContractUtility.Decompress(packed)) : UnpackedText(body, packed);
                var length = VerifiedXCore.Trillium.ContractReadWork.TextUnits(text);
                textUnits = length;
                if (text.TrimStart().StartsWith("#", StringComparison.Ordinal)) return All("it is a console command, not code");
                textUnits = length + FaultedParseUnits(text); // where the parser faults, below, that is what it counts
                var tree = global::Trillium.Syntax.SyntaxTree.Parse(text, preventLoopsAndRecursion: true); // as the node parses it
                textUnits = ParsedBodyUnits(text, tree);
                if (tree.Diagnostics.Length > 0) return All("it does not parse");
                var declared = new HashSet<string>(StringComparer.Ordinal);
                var calls = new List<string>();
                var pending = new Stack<global::Trillium.Syntax.SyntaxNode>();
                pending.Push(tree.Root);
                while (pending.Count > 0)
                {
                    var node = pending.Pop();
                    if (node is global::Trillium.Syntax.DoWhileStatementSyntax) return All("it has a do-while loop", neverRuns: false);
                    if (node is global::Trillium.Syntax.FunctionDeclarationSyntax function) declared.Add(function.Identifier.Text);
                    if (node is global::Trillium.Syntax.CallExpressionSyntax call) calls.Add(call.Identifier.Text);
                    foreach (var child in node.GetChildren())
                        pending.Push(child);
                }
                calls.RemoveAll(name => declared.Contains(name) || PureBuiltins.Contains(name));
                // The name is the body's own text, and is kept with the verdict: no more of it than a name needs.
                static string? Outside(string? name) => name == null ? null : $"it calls {(name.Length > 64 ? name[..64] + "..." : name)}()";
                return new BodyFacts(
                    Outside(calls.FirstOrDefault()),
                    Outside(calls.FirstOrDefault(name => !TypeConversions.Contains(name))),
                    Outside(calls.FirstOrDefault(name => !TypeConversions.Contains(name) && name != "dateProc")),
                    textUnits.Value, TakesHeight: declared.Contains("DynamicEvolve"));
            }
            catch (Exception ex)
            {
                return All(CannotBeRead) with { Fault = ex is not System.IO.EndOfStreamException && VerifiedXCore.Data.StateData.IsNodeLocalFault(ex) ? ex : null };
            }
        }

        /// <summary>
        /// Whether reading a body's text (unpacking and parsing it) failed for a reason of this node, its disk or its memory, not of the text.
        /// A lack of memory is one only for a text within the limits of a body: a longer one, which a block below them can carry, takes more
        /// than a node need have, and a node that stopped at it would never get past that block.
        /// </summary>
        internal static bool TextFaultIsThisNodes(Exception ex, string code, bool packed = true)
        {
            if (ex is System.IO.EndOfStreamException || !VerifiedXCore.Data.StateData.IsNodeLocalFault(ex)) return false;
            if (ex is VerifiedXCore.Data.NodeStateFaultException) return true;
            return !IsLackOfMemory(ex) || WithinTextLimits(code, packed);
        }

        /// <summary>Whether <paramref name="ex"/>, or what it was thrown for, is a lack of memory.</summary>
        internal static bool IsLackOfMemory(Exception? ex)
        {
            for (var e = ex; e != null; e = e.InnerException)
                if (e is OutOfMemoryException) return true;
            return false;
        }

        /// <summary>
        /// Whether running contract code, not only reading its text, failed for a reason of this node where the answer is the chain's. A lack
        /// of memory is one only where what the code can take has a bound: within the limits of a run (from Globals.ContractRunLimitsHeight),
        /// and in a read that made no more text and runs than a judged one may (<paramref name="runs"/>: what has run it; null before the
        /// first). Without one, code no node has the memory for could be written, and no node would ever get past a block with it.
        /// </summary>
        internal static bool RunFaultIsThisNodes(Exception ex, string code, VerifiedXCore.Trillium.TrilliumRepl? runs, bool packed = true) =>
            ex is not VerifiedXCore.Data.NodeStateFaultException && VerifiedXCore.Trillium.ContractReadScope.ReadsForTheChain && TextFaultIsThisNodes(ex, code, packed)
            && (!IsLackOfMemory(ex) || (VBTCService.ReadIsRunLimited && runs?.WithinAJudgedRead != false));

        /// <summary>Whether contract code is no longer than a body may be, in characters and in tokens. Unpacks it no further than that.</summary>
        private static bool WithinTextLimits(string code, bool packed)
        {
            try
            {
                if (packed)
                {
                    byte[] data;
                    try { data = BoundedDecode.Base64(code, 2 * MaxContractBodyChars); }
                    catch (FormatException) { return false; } // longer than a body is, or no packed code: that is the text's, on every node
                    if (SmartContractUtility.DecompressAtMost(data, 2 * MaxContractBodyChars) is not { } unpacked) return false;
                    code = System.Text.Encoding.Unicode.GetString(unpacked);
                }
                return code.Length <= MaxContractBodyChars && global::Trillium.Syntax.SyntaxTree.CountTokens(code, MaxContractBodyTokens) <= MaxContractBodyTokens;
            }
            catch { return true; } // the little this takes is not there either
        }

        /// <summary>
        /// Whether a decompiled contract is a vault as every node will read it at every time: it carries the
        /// TokenizationV2 feature and no other. Its code is timeless too, which the caller has asked of its text before it
        /// ran the code (<see cref="ContractCodeIsTimeless(string?, out Exception?, string?)"/>): asked again here, a fault of this node
        /// in between would be a "no" the caller keeps.
        ///
        /// "Is this contract a vault" was answered by running the contract's code and looking for the feature. Contract
        /// code can read the clock (dateProc), and the decompiler hands an evolving contract the node's tip height, so
        /// the same stored code could be a vault on one node and not on another, or become one later: an NFT that
        /// turns into a "vault" naming any funded Bitcoin address after it was minted (no key ceremony was ever
        /// checked), or an S3C vault that stops saying it is one and so may use the bridge (second path audit,
        /// 14 October 2026). With one feature and no outside input the code has nothing to depend on.
        /// </summary>
        public static bool VaultCodeIsPlain(SmartContractMain? decompiled) =>
            decompiled?.Features != null
            && decompiled.Features.Count(f => f != null) == 1
            && decompiled.Features.Any(f => f != null && f.FeatureName == FeatureName.TokenizationV2);

        /// <summary>The deposit script a vault creation would register, as hex; null when the transaction creates no vault.</summary>
        public static string? CreatedVaultDepositScript(Transaction tx, long height)
        {
            try
            {
                if (CreatedContractUid(tx, height) == null) return null;
                var payload = SmartContractDeployBinding.ReadPayload(tx.Data);
                if (string.IsNullOrEmpty(payload.Data)) return null;
                if (!ContractCodeIsTimeless(payload.Data)) return null;
                var decompiled = SmartContractMain.ReadCarriedInMemory(payload.Data);
                var v2 = decompiled?.Features?.FirstOrDefault(f => f != null && f.FeatureName == FeatureName.TokenizationV2);
                if (v2 == null) return null;
                var feature = v2.FeatureFeatures as TokenizationV2Feature
                    ?? Newtonsoft.Json.JsonConvert.DeserializeObject<TokenizationV2Feature>(v2.FeatureFeatures?.ToString() ?? "");
                return VerifiedXCore.Bitcoin.Attestation.BtcCanonicalWithdrawal.TryDestinationScript(feature?.DepositAddress, out var script)
                    ? script : null;
            }
            catch (Exception ex) when (ex is not VerifiedXCore.Data.NodeStateFaultException) { return null; }
        }

        // ── NEW-29: contract code must be deterministic and must terminate ──────────────────────────────────────

        /// <summary>The language built-ins whose result differs between nodes (unseeded random; the node's console).</summary>
        public static readonly string[] NondeterministicBuiltins = { "rand", "input" };

        /// <summary>
        /// Two more, refused from Globals.PathAuditRulesHeight: `send` writes a table that lives as long as the node's
        /// process and throws on a second call with the same key (a body using it is read once per process and never
        /// again), and `createSig` draws a random number. Neither is used by any contract the node writes. The
        /// remaining input from outside the code, the clock (dateProc), is answered from the block's timestamp
        /// (<see cref="ContractClock"/>).
        /// </summary>
        public static readonly string[] ProcessBoundBuiltins = { "send", "createSig" };

        /// <summary>The built-ins that catch any fault in their arguments and answer with nothing: the code runs on, and may do it again.</summary>
        internal static readonly string[] CatchingBuiltins = { "getTokenDetails", "getVotingRules" };

        /// <summary>
        /// Every node runs contract code to read a contract (VX-01, VX-02, NEW-26, NEW-28, token-deploy apply), so the code
        /// must give every node the same answer and must finish. Trillium's rand() is unseeded and input() reads the node's
        /// console: a body whose minter or features depend on them is accepted by some nodes and refused by others. A
        /// do-while loop is the one unbounded construct the parse-time loop/recursion ban does not catch. A transaction that
        /// carries a contract body using any of these is refused, before anything runs it. Only bodies that parse are
        /// examined, on their syntax tree: a body with a parse error never runs (Compilation.Evaluate stops first), and
        /// words inside a broken multi-line string (e.g. "do" in a description) must not refuse it. No mainnet or testnet
        /// body uses these, so there is no activation height. Null when the rule passes.
        /// </summary>
        /// <summary>Replaceable for tests: the node's parse of a contract body.</summary>
        internal static Func<string, global::Trillium.Syntax.SyntaxTree> ParseContractBody =
            text => global::Trillium.Syntax.SyntaxTree.Parse(text, preventLoopsAndRecursion: true);

        public const int MaxContractBodyTokens = 65_536;

        /// <summary>
        /// A body compresses about a thousandfold, so a 30 KB transaction can carry tens of millions of characters, and
        /// reading 10 million of them takes about 800 MB. The largest body on mainnet or testnet is 72,241 characters.
        /// </summary>
        public const int MaxContractBodyChars = 1 << 20;

        /// <summary>
        /// Limits on <see cref="ContractCallCost"/>. Depth 512 is about 100 plainly chained calls, where a 1 MB stack holds
        /// over 1,500; 100,000 calls run in about 15 ms. The deepest body on mainnet or testnet scores 22 and makes 3 calls.
        /// </summary>
        public const int MaxContractCallDepth = 512;
        public const long MaxContractCalls = 100_000;

        /// <summary>
        /// Limits on the work of reading a body that no run limit counts, from Globals.ContractReadLimitsHeight in a block
        /// and at every height at admission (<see cref="ContractBodyAllowed"/>). The compiler walks a body's syntax tree by
        /// recursion, a body with a syntax error included (it is compiled before the error stops it running), so its
        /// depth is held to the call-depth limit a body that parses already meets. Compile work is
        /// <see cref="ContractCompileCost"/>: a read compiles the body again for every run, so one compile is held to a
        /// small part of <see cref="VerifiedXCore.Trillium.ContractReadBudget.MaxCompileWork"/>. Call work is
        /// <see cref="ContractCallWork"/> for one run (each unit a few nanoseconds, so the limit is about 10 ms; the widest call
        /// fan <see cref="MaxContractCalls"/> allows lays out about a million). The node's own contracts compile in under
        /// 13,000 units, lay out under 15,000 per run, and nest under 20 deep.
        /// </summary>
        public const int MaxContractSyntaxDepth = MaxContractCallDepth;
        public const long MaxContractCompileWork = 100_000;
        public const long MaxContractCallWork = 4_000_000;

        /// <summary>
        /// Refused from Globals.ContractReadLimitsHeight (at admission at every height): `validateSig` runs a full signature
        /// check, and first decodes the key its argument carries in time that grows with the square of its length, for a
        /// step or two of the run limits. No contract the node writes calls it.
        /// </summary>
        public static readonly string[] UncountedBuiltins = { "validateSig" };

        /// <summary>
        /// The units of one call of a built-in that makes or checks a signature, a few milliseconds each; 0 for any other. A body stored
        /// before new ones were refused these may call them.
        /// </summary>
        private static long SignatureUnits(string builtin) => builtin switch { "validateSig" => 16_000, "createSig" => 32_000, _ => 0 };

        public static string? ContractBodyAllowed(Transaction tx, long height = 0, bool inBlock = false)
        {
            // A producer asks it of the same transaction three times in making a block: allowed once, it is, and counts the same.
            var craftKey = VerifiedXCore.Trillium.CraftReads.KeyOf(tx?.Data, height);
            if (craftKey == null) return CarriedBodiesAllowed(tx, height, inBlock);
            if (VerifiedXCore.Trillium.CraftReads.Allowed(craftKey) is { } counted)
            {
                VerifiedXCore.Trillium.ContractReadWork.Note(counted);
                return null;
            }
            using var work = VerifiedXCore.Trillium.ContractReadWork.Begin();
            var refusal = CarriedBodiesAllowed(tx, height, inBlock);
            if (refusal == null) VerifiedXCore.Trillium.CraftReads.KeepAllowed(craftKey, work.Units);
            return refusal;
        }

        private static string? CarriedBodiesAllowed(Transaction? tx, long height, bool inBlock)
        {
            var alsoRefused = height >= Globals.PathAuditRulesHeight ? ProcessBoundBuiltins : Array.Empty<string>();
            // The size, nesting and call limits: always at admission, in a block from ContractBodyLimitsHeight.
            var limits = !inBlock || height >= Globals.ContractBodyLimitsHeight;
            // The limits on the whole work of reading the transaction's bodies: always at admission, in a block from
            // ContractReadLimitsHeight. Below it a block's bodies are judged as before.
            var readLimits = !inBlock || height >= Globals.ContractReadLimitsHeight;
            if (readLimits) alsoRefused = alsoRefused.Concat(UncountedBuiltins).ToArray();
            using var budget = readLimits ? VerifiedXCore.Trillium.ContractReadBudget.Begin() : null;
            // What the budget counted, added to the block's carried-body read work as the judgment ends, however it ends
            // (disposed before the budget is). Read nowhere else: only these reads are counted (ContractReadWork).
            // With it the length of every body, broken ones too: always at admission, in a block from
            // ContractTextReadCountHeight.
            using var counted = new CountsReadWork(budget, countsText: !inBlock || height >= Globals.ContractTextReadCountHeight)
            { Reads = height >= Globals.ContractTextReadCountHeight ? CarriedOtherBodyReads : CarriedBodyReads };
            // The bodies read so far cost more than VerifyTX lets one transaction's cost: refused as it would refuse them,
            // before the next is read. A transaction holds many bodies, and each is up to a megabyte of text.
            string? OverRoom() => inBlock ? CarriedReadOverBlockBudget(counted.Units, height) : CarriedReadOverAdmissionRoom(counted.Units, height);
            // Every spelling of the key the code that runs the body reads: always at admission, in a block from
            // ContractBodyKeySpellingHeight. Below it a block's bodies are found as they always were.
            var everySpelling = !inBlock || height >= Globals.ContractBodyKeySpellingHeight;
            foreach (var body in everySpelling ? CarriedContractBodies(tx?.Data) : CarriedContractBodiesBeforeKeySpelling(tx?.Data))
            {
                string text;
                byte[]? packed = null, unpacked;
                // The fee is on the packed body: under the limits it is unpacked no further than the most characters it
                // may have (two bytes each), so a small transaction cannot make every node unpack and read megabytes.
                try
                {
                    packed = Convert.FromBase64String(body);
                    unpacked = limits ? SmartContractUtility.DecompressAtMost(packed, 2 * MaxContractBodyChars) : SmartContractUtility.Decompress(packed);
                }
                catch (Exception ex) when (!TextFaultIsThisNodes(ex, body)) // not a contract body: nothing ever runs it, but every reader unpacks it as far as this did
                {
                    // Its other readers go no further into it than this did: they are told of the fault.
                    if (ex is System.IO.InvalidDataException) VerifiedXCore.Trillium.ContractReadWork.KeepFaultyPacked(body, ex.Message);
                    counted.AddText(VerifiedXCore.Trillium.ContractReadWork.UnpackUnits(packed, 2 * MaxContractBodyChars));
                    if (OverRoom() is { } unpackedOverRoom) return unpackedOverRoom;
                    continue;
                }
                if (unpacked == null)
                {
                    counted.AddText(VerifiedXCore.Trillium.ContractReadWork.UnpackUnits(packed, 2 * MaxContractBodyChars));
                    return $"Contract code is too large: more than {MaxContractBodyChars} characters.";
                }
                text = System.Text.Encoding.Unicode.GetString(unpacked);
                // Its length counts before anything reads through it.
                counted.AddText(VerifiedXCore.Trillium.ContractReadWork.TextUnits(text));
                if (OverRoom() is { } textOverRoom) return textOverRoom;
                // A parser fault is a refusal, as in NotTimelessBecause: thrown, it left VerifyTX as an exception (which
                // already made a block carrying it invalid, so validity is unchanged). A fault of this node is none, here and
                // where the body is unpacked: it is passed on, and VerifyTX gives no verdict for it.
                var parsed = false;
                try
                {
                    // Parse work grows with the body: a bounded body keeps every node's read of it short. The largest
                    // body on mainnet or testnet is under 2,000 tokens.
                    // Counting the tokens reads the body up to the most it may have: its length is bounded first.
                    if (limits && text.Length > MaxContractBodyChars)
                        return $"Contract code is too large: {text.Length} characters, at most {MaxContractBodyChars}.";
                    var tokens = limits ? global::Trillium.Syntax.SyntaxTree.CountTokens(text, MaxContractBodyTokens) : 0;
                    if (tokens > MaxContractBodyTokens)
                    {
                        counted.AddText(tokens); // refused, and counted against its sender (admission)
                        return $"Contract code is too large: more than {MaxContractBodyTokens} tokens.";
                    }
                    var tree = ParseContractBody(text); // as the node parses it
                    // What the parse cost counts whatever is then said of the body, a refusal included. (0 below the read limits, where nothing counts.)
                    var measure = default(CodeMeasure);
                    var compileCost = readLimits ? ContractCompileCost(tree.Root, out measure) : (Depth: 0, Work: 0L);
                    // One that costs more to compile than it may is refused, so nothing reads it again: it counts as one at the limit.
                    counted.AddText(ParseUnits(tree, Math.Min(compileCost.Work, MaxContractCompileWork), measure.Once, measure.Nodes));
                    parsed = true;
                    // Trillium stops reading code nested past its depth limit; such a body is refused rather than skipped
                    // as a parse error, so no later reader of it is the first to meet it.
                    if (limits && tree.Diagnostics.Any(d => d.Message == global::Trillium.Syntax.SyntaxTree.NestingTooDeepMessage))
                        return "Contract code is nested too deeply.";
                    // Every reader compiles the body, one with a syntax error too (it is compiled before the error stops
                    // it running): such a body's depth and compile work are bounded before it is passed over.
                    // Not run here, it left nothing in the budget: the one compile each reader does is counted with its parse.
                    if (tree.Diagnostics.Length > 0)
                    {
                        if (CompileRefusal(compileCost) is { } brokenRefusal)
                            return brokenRefusal;
                        if (OverRoom() is { } brokenOverRoom) return brokenOverRoom;
                        continue;
                    }
                    // Without loops or recursion, a chain of calls is what deepens the evaluator's stack and a fan of them
                    // what lengthens its run: both are bounded before any node runs the code.
                    var (callDepth, calls) = limits ? ContractCallCost(tree.Root) : (0, 0L);
                    if (callDepth > MaxContractCallDepth)
                        return "Contract code nests calls too deeply.";
                    if (calls > MaxContractCalls)
                        return "Contract code makes too many calls.";
                    // The depth and compile work of the body; what each call makes the evaluator lay out, and the calls
                    // to the clock a block answers with code of its own (ContractClock), which the count above leaves out.
                    if (readLimits)
                    {
                        if (CompileRefusal(compileCost) is { } compileRefusal)
                            return compileRefusal;
                        var (callsWithBuiltins, callWork) = ContractCallWork(tree.Root, out var builtins);
                        if (callsWithBuiltins > MaxContractCalls)
                            return "Contract code makes too many calls.";
                        if (callWork > MaxContractCallWork)
                            return "Contract code calls more code than a contract may.";
                        (budget!.CallWorkPerRun, budget.Builtins) = (callWork, builtins);
                        // A block compiles the body with the clock function ContractClock writes in front of it; admission
                        // counts the body as the next block will compile it, so what it admits a block can include.
                        // (Under a block's clock, as the producer's pass over the pool reads, it already has that in front of it.)
                        budget.BodyCompileWork = inBlock || ContractClock.IsSet ? 0 : ClockCompileWork(text, tree.Root, height);
                    }
                    var pending = new Stack<global::Trillium.Syntax.SyntaxNode>();
                    pending.Push(tree.Root);
                    while (pending.Count > 0)
                    {
                        var node = pending.Pop();
                        if (node is global::Trillium.Syntax.DoWhileStatementSyntax)
                            return "Contract code may not use a do-while loop.";
                        if (node is global::Trillium.Syntax.CallExpressionSyntax call
                            && (NondeterministicBuiltins.Contains(call.Identifier.Text) || alsoRefused.Contains(call.Identifier.Text)))
                            return $"Contract code may not call {call.Identifier.Text}().";
                        foreach (var child in node.GetChildren())
                            pending.Push(child);
                    }
                    // A run as the node reads the body, within the contract run limits: what no rule above measures (a
                    // string doubled line after line, long text compared over and over) stops the run, and the body is
                    // refused, so no reader that falls back on a body it cannot run ever meets one a limit stopped.
                    // Always at admission, in a block from ContractRunLimitsHeight (and from ContractReadLimitsHeight, where
                    // the read also counts against the transaction's ContractReadBudget).
                    // From Globals.TokenIconFormatHeight a token icon in the body is empty or a small PNG or JPEG image
                    // (TokenIconFormat), judged on this same read: wallets draw it for every holder.
                    var runRead = !inBlock || height >= Globals.ContractRunLimitsHeight || readLimits;
                    var iconRule = height >= Globals.TokenIconFormatHeight;
                    SmartContractMain? read = null;
                    Exception? failed = null;
                    if ((runRead || iconRule) && VerifiedXCore.Trillium.ContractRunLimits.StoppedBy(body, out read, out failed) is { } stopped && runRead)
                        return $"Contract code costs more to run than a contract may: {stopped}";
                    if (read?.Features?.Any(f => f != null && f.FeatureName == FeatureName.TokenizationV2) == true) counted.Reads = CarriedBodyReads;
                    // Kept for the rules and the apply that ask the same of it, where no limit can have changed its answer: what they
                    // would read themselves, on any node, is then the same. One can where the read went past what it may count
                    // (ContractReadBudget.PastLimit), or below the height, where a producer's pass over its pool cannot tell.
                    if (readLimits && VerifiedXCore.Trillium.ContractReadBudget.Holds && !budget!.PastLimit
                        && (read != null || (failed != null && !VerifiedXCore.Data.StateData.IsNodeLocalFault(failed))))
                        SmartContractMain.KeepCarried(body, read, failed?.Message);
                    if (iconRule && TokenIconFormat.ContractRefusal(read) is { } badIcon)
                        return badIcon;
                    if (OverRoom() is { } readOverRoom) return readOverRoom;
                }
                catch (Exception ex) when (!TextFaultIsThisNodes(ex, body))
                {
                    if (!parsed) counted.AddText(FaultedParseUnits(text));
                    ErrorLogUtility.LogError($"Contract body of {tx?.Hash} could not be read: {ex.Message}", "LedgerIntegrityRules.ContractBodyAllowed()");
                    return "Contract code cannot be read.";
                }
            }
            return null;
        }

        /// <summary>
        /// The most times a carried body is read on a node in judging and applying its transaction: once here, which the creation
        /// rules and the apply take the answer of (SmartContractMain.ReadCarriedInMemory), once to tell whether the contract made is
        /// a vault, and for a vault once for the facts kept of it and once for its holders' view (VBTCService, VBTCChainView).
        /// The block's sum counts each carried body that many times over.
        /// </summary>
        public const int CarriedBodyReads = 4;

        /// <summary>
        /// The same for a transaction that carries no vault's body, counted so from <see cref="Globals.ContractTextReadCountHeight"/>: once
        /// here, and once to tell that the contract made is no vault.
        /// </summary>
        public const int CarriedOtherBodyReads = 2;

        /// <summary>
        /// Adds what the carried bodies cost to read, for each of their reads (<see cref="Reads"/>), to the open
        /// ContractReadWork scopes when disposed: what the budget counted and, where text counts, the length of every body
        /// (<see cref="AddText"/>) and the text the runs worked through.
        /// </summary>
        private sealed class CountsReadWork : IDisposable
        {
            private readonly VerifiedXCore.Trillium.ContractReadBudget? _budget;
            private readonly bool _countsText;
            private long _text;

            public CountsReadWork(VerifiedXCore.Trillium.ContractReadBudget? budget, bool countsText) { _budget = budget; _countsText = countsText; }

            /// <summary>How many times over the bodies count: <see cref="CarriedBodyReads"/>, or <see cref="CarriedOtherBodyReads"/>.</summary>
            public int Reads { get; set; } = CarriedBodyReads;

            public void AddText(long units) => _text = VerifiedXCore.Trillium.ContractReadWork.Add(_text, units);

            /// <summary>The units counted so far, for each of the reads; 0 where the read limits do not hold.</summary>
            public long Units
            {
                get
                {
                    if (_budget == null) return 0;
                    var once = VerifiedXCore.Trillium.ContractReadUnits.Of(_budget, _text).Counted(_countsText);
                    return once > long.MaxValue / Reads ? long.MaxValue : once * Reads;
                }
            }

            public void Dispose()
            {
                if (_budget == null) return;
                VerifiedXCore.Trillium.ContractReadWork.Note(Units);
                _budget.BodyText = _text;
            }
        }

        /// <summary>
        /// The compile work the clock function adds to a body as a block at <paramref name="height"/> made now would run it
        /// (<see cref="ContractClock.Prepare"/>, from that block's time): the cost of the code it runs less the cost of the
        /// body. 0 when that block would run the body as it is.
        /// </summary>
        internal static long ClockCompileWork(string text, global::Trillium.Syntax.SyntaxNode root, long height)
        {
            string asRun;
            using (ContractClock.ForBlock(TimeUtil.GetTime(), height))
                asRun = ContractClock.Prepare(text);
            if (asRun == text) return 0;
            var work = ContractCompileCost(ParseContractBody(asRun).Root, out var withClock).Work - ContractCompileCost(root, out var without).Work;
            // The function's name is declared again for every run before one: a unit for each of its characters, at most.
            return Math.Max(0, work + withClock.Once - without.Once + withClock.Declared - without.Declared);
        }

        /// <summary>Why compiling a body of this cost (<see cref="ContractCompileCost"/>) takes more than <see cref="ContractBodyAllowed"/> allows; null when it does not.</summary>
        private static string? CompileRefusal((int Depth, long Work) cost)
        {
            if (cost.Depth > MaxContractSyntaxDepth)
                return "Contract code is nested too deeply.";
            if (cost.Work > MaxContractCompileWork)
                return "Contract code costs more to compile than a contract may.";
            return null;
        }

        /// <summary>
        /// What parsing a body costs a read of it, as units, on top of its length: its syntax errors, its compile work, eight for
        /// every node (each parse makes it, and the parser and the rules walk to it), <see cref="FunctionUnits"/> for every function, and a thirty-second of its functions for each function the parser may have
        /// reported as calling itself, as it looks for each of those through all of them; it reports each as a syntax error.
        /// Of code with a syntax error, which is compiled once and never runs, also what that compile takes on top of its work
        /// (<paramref name="once"/>). Read from the tree alone. Every node that reads a body parses it, stored or carried, also one that is
        /// never run. <paramref name="compileWork"/>, <paramref name="once"/> and the last two parts count no further than the caller and a read's own limit let them:
        /// a body stored before the limits on carried ones must still fit a block.
        /// </summary>
        private static long ParseUnits(global::Trillium.Syntax.SyntaxTree tree, long compileWork, long once, long nodes)
        {
            var functions = tree.Root.Members.Count(m => m is global::Trillium.Syntax.FunctionDeclarationSyntax);
            return VerifiedXCore.Trillium.ContractReadWork.SyntaxErrorUnits(tree.DiagnosticCount) + compileWork + (tree.Diagnostics.Length > 0 ? once : 0)
                + Math.Min(8 * nodes + FunctionUnits * functions, VerifiedXCore.Trillium.ContractReadBudget.MaxCompileWork)
                + Math.Min(Math.Min(tree.DiagnosticCount, functions) * (long)functions / 32, VerifiedXCore.Trillium.ContractReadBudget.MaxCompileWork);
        }

        /// <summary>
        /// What each function a body declares takes a read of it, as units: the parser looks for functions that call themselves each time it
        /// parses the code, four or five times a read, and goes to every part of each function several times for that.
        /// </summary>
        private const long FunctionUnits = 256;

        /// <summary>What the length of a body, parsed as <paramref name="tree"/>, and parsing it cost a read of it, as units.</summary>
        internal static long ParsedBodyUnits(string text, global::Trillium.Syntax.SyntaxTree tree)
        {
            var compileWork = ContractCompileCost(tree.Root, out var measure).Work;
            return VerifiedXCore.Trillium.ContractReadWork.TextUnits(text)
                + ParseUnits(tree, Math.Min(compileWork, VerifiedXCore.Trillium.ContractReadBudget.MaxCompileWork),
                    Math.Min(measure.Once, VerifiedXCore.Trillium.ContractReadBudget.MaxCompileWork), measure.Nodes);
        }

        /// <summary>
        /// The same for a body the parser faults on, which leaves no tree to count: twelve for each character, as much as the
        /// densest code takes to parse. A carried one is refused.
        /// </summary>
        private static long FaultedParseUnits(string text) => Math.Min(12L * text.Length, VerifiedXCore.Trillium.ContractReadBudget.MaxCompileWork);

        /// <summary>
        /// The size and nesting limits <see cref="ContractBodyAllowed"/> holds a new body to, for a body this node is about
        /// to run for itself outside transaction validation (a wallet saving a contract it was sent): unpacked no further
        /// than the most characters a body may have, its tokens counted, and its syntax and call depth read from the tree
        /// without recursion, so the runner never meets a body its stack cannot hold. <paramref name="text"/> is the body's
        /// text when it is within them. No height: what a node reads for itself. Null when the body is within them.
        /// </summary>
        public static string? ContractBodyReadRefusal(string? body, bool alreadyDecoded, out string? text)
        {
            text = null;
            if (string.IsNullOrEmpty(body)) return "Contract code is empty.";
            string decoded;
            if (alreadyDecoded)
                decoded = body;
            else
            {
                byte[]? unpacked;
                // Packed text is no longer than the text it unpacks to.
                try { unpacked = SmartContractUtility.DecompressAtMost(BoundedDecode.Base64(body, 2 * MaxContractBodyChars), 2 * MaxContractBodyChars); }
                catch { return "Contract code cannot be read."; }
                if (unpacked == null)
                    return $"Contract code is too large: more than {MaxContractBodyChars} characters.";
                decoded = System.Text.Encoding.Unicode.GetString(unpacked);
            }
            if (decoded.Length > MaxContractBodyChars)
                return $"Contract code is too large: {decoded.Length} characters, at most {MaxContractBodyChars}.";
            try
            {
                if (global::Trillium.Syntax.SyntaxTree.CountTokens(decoded, MaxContractBodyTokens) > MaxContractBodyTokens)
                    return $"Contract code is too large: more than {MaxContractBodyTokens} tokens.";
                var tree = ParseContractBody(decoded);
                if (tree.Diagnostics.Any(d => d.Message == global::Trillium.Syntax.SyntaxTree.NestingTooDeepMessage))
                    return "Contract code is nested too deeply.";
                if (CompileRefusal(ContractCompileCost(tree.Root)) is { } compileRefusal)
                    return compileRefusal;
                if (tree.Diagnostics.Length == 0)
                {
                    var (callDepth, calls) = ContractCallCost(tree.Root);
                    if (callDepth > MaxContractCallDepth)
                        return "Contract code nests calls too deeply.";
                    if (calls > MaxContractCalls)
                        return "Contract code makes too many calls.";
                    var (callsWithBuiltins, callWork) = ContractCallWork(tree.Root);
                    if (callsWithBuiltins > MaxContractCalls)
                        return "Contract code makes too many calls.";
                    if (callWork > MaxContractCallWork)
                        return "Contract code calls more code than a contract may.";
                }
            }
            catch (Exception ex)
            {
                ErrorLogUtility.LogError($"Contract body could not be read: {ex.Message}", "LedgerIntegrityRules.ContractBodyReadRefusal()");
                return "Contract code cannot be read.";
            }
            text = decoded;
            return null;
        }

        /// <summary>
        /// The most a run of the code can cost the evaluator, read from the syntax tree, so every node gets the same answer
        /// without running anything. Depth: the syntax depth of each function along the deepest call chain, added up (the
        /// evaluator's stack grows with it). Calls: the most function calls one run makes, every branch taken (its time
        /// grows with it). The parser refuses call cycles; any that remain count as unbounded.
        /// </summary>
        internal static (int Depth, long Calls) ContractCallCost(global::Trillium.Syntax.CompilationUnitSyntax root)
        {
            const long Saturated = 1L << 50; // a sum of two never overflows a long
            var members = root.Members;
            var n = members.Length;
            var index = new Dictionary<(string, int), int>();
            for (var i = 0; i < n; i++)
                if (members[i] is global::Trillium.Syntax.FunctionDeclarationSyntax f)
                    index.TryAdd((f.Identifier.Text, f.Parameters.Count), i);

            var ownDepth = new int[n];
            var callers = new List<int>[n]; // one entry per call site
            var waiting = new int[n];       // call sites in the member whose callee is not yet costed
            for (var i = 0; i < n; i++) callers[i] = new List<int>();
            for (var i = 0; i < n; i++)
            {
                var pending = new Stack<(global::Trillium.Syntax.SyntaxNode Node, int Depth)>();
                pending.Push((members[i], 1));
                while (pending.Count > 0)
                {
                    var (node, d) = pending.Pop();
                    ownDepth[i] = Math.Max(ownDepth[i], d);
                    if (node is global::Trillium.Syntax.CallExpressionSyntax call
                        && index.TryGetValue((call.Identifier.Text, call.Arguments.Count), out var callee))
                    {
                        callers[callee].Add(i);
                        waiting[i]++;
                    }
                    foreach (var child in node.GetChildren())
                        pending.Push((child, d + 1));
                }
            }

            // Callees before callers.
            var depth = (int[])ownDepth.Clone();
            var calls = new long[n];
            var ready = new Queue<int>(Enumerable.Range(0, n).Where(i => waiting[i] == 0));
            var costed = 0;
            while (ready.Count > 0)
            {
                var i = ready.Dequeue();
                costed++;
                foreach (var caller in callers[i])
                {
                    depth[caller] = Math.Max(depth[caller], ownDepth[caller] + depth[i]);
                    calls[caller] = Math.Min(Saturated, calls[caller] + 1 + calls[i]);
                    if (--waiting[caller] == 0) ready.Enqueue(caller);
                }
            }
            if (costed < n) return (int.MaxValue, long.MaxValue);

            // The body's own statements run together in one evaluation; each function is also an entry point.
            var globals = Enumerable.Range(0, n).Where(i => members[i] is global::Trillium.Syntax.GlobalStatementSyntax)
                .Aggregate(0L, (sum, i) => Math.Min(Saturated, sum + calls[i]));
            return (n == 0 ? 0 : depth.Max(), Math.Max(globals, n == 0 ? 0 : calls.Max()));
        }

        /// <summary>
        /// The depth of a syntax tree and the work of compiling it once, read from the tree alone, so every node gets the
        /// same answer; the tree need not parse cleanly. The compiler walks the tree by recursion, so the depth is its
        /// stack. The work counts every node, and two steps of the compiler whose work grows faster than the code:
        /// <list type="bullet">
        /// <item>its measure of where each expression it binds lies in the text, which lists the children of a node and
        /// walks its first and its last child down to a token: for an operator or an assignment that is the whole chain
        /// beneath it, so chains nested in each other (<c>q = q = q = 1</c>) cost the square of their length. Every
        /// expression outside an operator or parentheses is counted as measured.</item>
        /// <item>its check that every path of a function returning a value returns, which removes the unreachable blocks of
        /// the function one at a time and searches them all again after each: the square of the statements that end or
        /// start a block (conditions, else clauses, returns, loops), counted at an eighth (each step is a list search).</item>
        /// </list>
        /// </summary>
        internal static (int Depth, long Work) ContractCompileCost(global::Trillium.Syntax.SyntaxNode root) => ContractCompileCost(root, out _);

        /// <summary>
        /// What the work of <see cref="ContractCompileCost(global::Trillium.Syntax.SyntaxNode)"/> leaves out. <paramref name="Nodes"/>: every
        /// node, which each parse makes and walks. <paramref name="Unmeasured"/>: those within an operator or parentheses.
        /// <paramref name="Names"/>: the characters of every name, for each scope it is looked for in (the compiler hashes the whole name
        /// there), what comparing it with the names of those scopes takes at most, in characters too (<see cref="FiledNames"/>), and sixteen
        /// times the name of a function for each return in it, which the compiler's message of a value returned from one that returns none repeats.
        /// <paramref name="Declared"/>: the same for declaring the names the code declares outside any function or block, which every later
        /// run does again for each run before it. <paramref name="TextWeight"/>: how many units, for every four characters, the text a run
        /// works through costs on top of what joining text does, when the code calls a built-in that works each character over: one for
        /// getProperties and send, which split it. By name alone, a function of the code's own by such a name included, and one the code
        /// declares as getProperties also where it does not call it: the node's read does. <c>Once</c>: what one
        /// compile of the code alone takes of these, as units.
        /// </summary>
        internal readonly record struct CodeMeasure(long Nodes, long Unmeasured, long Names, long Declared, int TextWeight)
        {
            public long Once => Unmeasured + (Names + Declared) / 256;
        }

        /// <summary>What comparing <paramref name="name"/> with one other takes, as characters hashed: four, and one for every sixteen it has.</summary>
        private static long CompareCharacters(string name) => 4 + name.Length / 16;

        /// <summary>
        /// The compiler files the names of a scope by hash; names in the same place of the table are compared in turn. <c>Longest</c>: the most
        /// names in one place. <c>Filed</c>: what declaring them all takes in comparisons, two rounds for each name, as characters
        /// (<see cref="CompareCharacters"/>). Filed here as the runtime's string tables file them: by
        /// <see cref="NameHash"/>, in tables of the sizes they grow through; past a hundred in one place they hash another way.
        /// Only a measure, the same on every node whatever its runtime does.
        /// </summary>
        internal static (long Longest, long Filed) FiledNames(IReadOnlyList<string> names)
        {
            const int most = 100;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var hashes = new List<uint>();
            var places = new int[NameTableSizes[0]];
            var (step, filed) = (0, 0L);
            foreach (var name in names)
            {
                if (!seen.Add(name)) continue; // refused by the compiler, not filed
                if (hashes.Count == places.Length && step + 1 < NameTableSizes.Length)
                {
                    places = new int[NameTableSizes[++step]];
                    foreach (var earlier in hashes) places[earlier % (uint)places.Length]++;
                }
                var hash = NameHash(name);
                hashes.Add(hash);
                filed += 2 * CompareCharacters(name) * Math.Min(most, places[hash % (uint)places.Length]++);
            }
            return (Math.Min(most, places.Max()), filed);
        }

        private static readonly int[] NameTableSizes = { 3, 7, 17, 37, 89, 197, 431, 919, 1931, 4049, 8419, 17519, 36353, 75431, 156437, 324449, 672827, 1395263 };

        /// <summary>The runtime's hash of a string in a table that has met no crowded place: the same in every process.</summary>
        internal static uint NameHash(string name)
        {
            uint Pair(int i) => (i < name.Length ? name[i] : 0u) | (i + 1 < name.Length ? (uint)name[i + 1] << 16 : 0u);
            uint Mix(uint hash, uint with) => (System.Numerics.BitOperations.RotateLeft(hash, 5) + hash) ^ with;
            var (first, second) = ((5381u << 16) + 5381u, (5381u << 16) + 5381u);
            var i = 0;
            for (; name.Length - i > 2; i += 4) (first, second) = (Mix(first, Pair(i)), Mix(second, Pair(i + 2)));
            if (i < name.Length) second = Mix(second, Pair(i));
            return first + second * 1566083941u;
        }

        internal static (int Depth, long Work) ContractCompileCost(global::Trillium.Syntax.SyntaxNode root, out CodeMeasure measure)
        {
            const long Saturated = 1L << 50;
            // Breadth first, so every child comes after its parent.
            var nodes = new List<global::Trillium.Syntax.SyntaxNode> { root };
            var depth = new List<int> { 1 };
            var firstChild = new List<int> { -1 };
            var lastChild = new List<int> { -1 };
            var measured = new List<bool> { true };
            var function = new List<int> { -1 }; // the function returning a value the node is in
            var scopes = new List<int> { 0 }; // the blocks, functions and loops the node is in, each with names of its own
            var scope = new List<int> { 0 };  // the innermost of them
            var named = new List<int> { 0 };  // the length of the name of the function the node is in
            var within = new List<int> { -1 };                       // per scope: the one it is in,
            var declares = new List<List<string>?> { null };         // the names it declares, in order,
            var compared = new List<long> { 0 };                     // and what comparing the names looked for from it with one other takes
            var (unmeasured, names, declared, textWeight) = (0L, 0L, 0L, 0);
            var branches = new Dictionary<int, long>(); // statements that end or start a block, per function returning a value
            var deepest = 1;
            for (var i = 0; i < nodes.Count; i++)
            {
                var parent = nodes[i];
                var insideChain = parent is global::Trillium.Syntax.BinaryExpressionSyntax
                    or global::Trillium.Syntax.UnaryExpressionSyntax or global::Trillium.Syntax.ParenthesizedExpressionSyntax;
                var inFunction = parent is global::Trillium.Syntax.FunctionDeclarationSyntax { Type: not null } ? i : function[i];
                var inNamed = parent is global::Trillium.Syntax.FunctionDeclarationSyntax { Identifier.Text: { } ofFunction } ? ofFunction.Length : named[i];
                var (inScopes, inScope) = (scopes[i], scope[i]);
                if (parent is global::Trillium.Syntax.BlockStatementSyntax or global::Trillium.Syntax.FunctionDeclarationSyntax or global::Trillium.Syntax.ForStatementSyntax)
                {
                    (inScopes, inScope) = (inScopes + 1, within.Count);
                    within.Add(scope[i]);
                    declares.Add(null);
                    compared.Add(0);
                }
                if (parent is global::Trillium.Syntax.CallExpressionSyntax call)
                    textWeight = Math.Max(textWeight, call.Identifier.Text is "getProperties" or "send" ? 1 : 0);
                if (parent is global::Trillium.Syntax.FunctionDeclarationSyntax { Identifier.Text: "getProperties" }) // the node's read calls it
                    textWeight = 1;
                var start = nodes.Count;
                foreach (var child in parent.GetChildren())
                {
                    nodes.Add(child);
                    depth.Add(depth[i] + 1);
                    firstChild.Add(-1);
                    lastChild.Add(-1);
                    measured.Add(!insideChain);
                    function.Add(inFunction);
                    scopes.Add(inScopes);
                    scope.Add(inScope);
                    named.Add(inNamed);
                    if (insideChain) unmeasured++;
                    if (child is global::Trillium.Syntax.ReturnStatementSyntax) names += 16L * inNamed;
                    if (child is global::Trillium.Syntax.SyntaxToken { Kind: global::Trillium.Syntax.SyntaxKind.IdentifierToken, Text: { } identifier })
                    {
                        names += identifier.Length * (inScopes + 1L);
                        compared[inScope] += CompareCharacters(identifier);
                        var declaredIn = parent is global::Trillium.Syntax.FunctionDeclarationSyntax ? scope[i] // its name is one of the scope it stands in
                            : parent is global::Trillium.Syntax.VariableDeclarationSyntax or global::Trillium.Syntax.ParameterSyntax or global::Trillium.Syntax.ForStatementSyntax ? inScope : -1;
                        if (declaredIn >= 0) (declares[declaredIn] ??= new List<string>()).Add(identifier);
                        if (parent is global::Trillium.Syntax.FunctionDeclarationSyntax || (parent is global::Trillium.Syntax.VariableDeclarationSyntax && inScopes == 0))
                            declared += identifier.Length;
                    }
                    if (inFunction >= 0 && child is global::Trillium.Syntax.IfStatementSyntax or global::Trillium.Syntax.ElseClauseSyntax
                            or global::Trillium.Syntax.ReturnStatementSyntax or global::Trillium.Syntax.WhileStatementSyntax
                            or global::Trillium.Syntax.ForStatementSyntax or global::Trillium.Syntax.DoWhileStatementSyntax)
                        branches[inFunction] = branches.GetValueOrDefault(inFunction) + 1;
                }
                if (nodes.Count > start)
                {
                    firstChild[i] = start;
                    lastChild[i] = nodes.Count - 1;
                    deepest = Math.Max(deepest, depth[i] + 1);
                }
            }

            var span = new long[nodes.Count];
            var work = 0L;
            for (var i = nodes.Count - 1; i >= 0; i--)
            {
                // A token's place is its own; a node lists its children, then measures its first and its last.
                span[i] = firstChild[i] < 0 ? 1 : Math.Min(Saturated, 1 + (lastChild[i] - firstChild[i]) + span[firstChild[i]] + span[lastChild[i]]);
                if (measured[i]) work = Math.Min(Saturated, work + span[i]);
            }
            foreach (var count in branches.Values)
                work = Math.Min(Saturated, work + Math.Min(Saturated, count * count) / 8);
            // A name is looked for in its own scope and then in each around it, which come before it here.
            var longest = new long[within.Count];
            for (var s = 0; s < within.Count; s++)
            {
                var (chain, filed) = declares[s] is { } own ? FiledNames(own) : (0, 0);
                longest[s] = chain + (within[s] < 0 ? 0 : longest[within[s]]);
                names = Math.Min(Saturated, names + Math.Min(Saturated, compared[s] * longest[s]) + filed);
                if (s == 0) declared += filed;
            }
            measure = new(nodes.Count, unmeasured, names, declared, textWeight);
            return (deepest, work);
        }

        /// <summary>
        /// The most work one run of the code makes the evaluator do that its steps do not count, read from the syntax
        /// tree: every call into a function first lays out each statement of that function, those that never run
        /// included, so a call costs the size of the function it enters (its syntax nodes, at least its statements).
        /// Counted as <see cref="ContractCallCost"/> counts calls, every branch taken. Two built-ins are counted as calls
        /// too, unless the body declares its own: dateProc as a block runs it (<see cref="ContractClock"/>), entering a
        /// function with a branch for every date the body names, and getMethods, which writes out and sorts every
        /// function on each call.
        /// </summary>
        internal static (long Calls, long Work) ContractCallWork(global::Trillium.Syntax.CompilationUnitSyntax root) => ContractCallWork(root, out _);

        /// <summary>
        /// The built-ins the code calls that cost more than their steps: the most <paramref name="Units"/> one run can spend in them, whether
        /// one is of <see cref="CatchingBuiltins"/>, and whether one makes or checks a signature (<see cref="SignatureUnits"/>).
        /// </summary>
        internal readonly record struct BuiltinWork(long Units, bool Catches, bool Signs);

        /// <summary>The units of each syntax node evaluated within the arguments of a call of <see cref="CatchingBuiltins"/>.</summary>
        private const long PerCaughtNode = 8;

        /// <summary>
        /// As <see cref="ContractCallWork(global::Trillium.Syntax.CompilationUnitSyntax)"/>. <paramref name="builtins"/>: the most units one run
        /// can spend in built-ins that take far longer than a step, every branch taken: 64 for each call of one of the two of
        /// <see cref="CatchingBuiltins"/>, for the fault it can catch; eight for every syntax node evaluated within the arguments of those two,
        /// those of the functions called there included, as a fault passes through each expression it is raised within; one for each parameter
        /// of the code's functions, all of which every call of getMethods writes out; and <see cref="SignatureUnits"/>.
        /// </summary>
        internal static (long Calls, long Work) ContractCallWork(global::Trillium.Syntax.CompilationUnitSyntax root, out BuiltinWork builtins)
        {
            const long Saturated = 1L << 50; // a sum of two never overflows a long
            var members = root.Members;
            var n = members.Length;
            var index = new Dictionary<(string, int), int>();
            for (var i = 0; i < n; i++)
                if (members[i] is global::Trillium.Syntax.FunctionDeclarationSyntax f)
                    index.TryAdd((f.Identifier.Text, f.Parameters.Count), i);
            var functions = index.Count;
            var parameters = members.OfType<global::Trillium.Syntax.FunctionDeclarationSyntax>().Sum(f => (long)f.Parameters.Count);
            // In a block a body that declares no dateProc of its own runs behind the one ContractClock writes (whatever its
            // parameters, the one it declares is what a block runs: ContractClock leaves it alone).
            var clockIsBuiltin = !members.Any(m => m is global::Trillium.Syntax.FunctionDeclarationSyntax f && f.Identifier.Text == ClockBuiltin);
            var clock = n;       // the function a block puts in front of the code, when it reads the clock
            var methods = n + 1; // getMethods(), as the work of one call

            var size = new long[n + 2];
            var ownBuiltins = new long[n + 2];
            var callers = new List<(int Member, int Within)>[n + 2]; // one entry per call site, with how many catching calls' arguments it is in
            var waiting = new int[n + 2];       // call sites in the member whose callee is not yet costed
            var dates = new HashSet<string>(StringComparer.Ordinal);
            var (clockCalled, anyCatches, anySigns) = (false, false, false);
            for (var i = 0; i < n + 2; i++) callers[i] = new List<(int, int)>();
            for (var i = 0; i < n; i++)
            {
                var pending = new Stack<(global::Trillium.Syntax.SyntaxNode Node, int Within)>();
                pending.Push((members[i], 0));
                while (pending.Count > 0)
                {
                    var (node, within) = pending.Pop();
                    size[i]++;
                    ownBuiltins[i] = Math.Min(Saturated, ownBuiltins[i] + PerCaughtNode * within);
                    if (node is global::Trillium.Syntax.CallExpressionSyntax call)
                    {
                        var callee = -1;
                        if (index.TryGetValue((call.Identifier.Text, call.Arguments.Count), out var declared))
                            callee = declared;
                        else if (clockIsBuiltin && call.Identifier.Text == ClockBuiltin && call.Arguments.Count == 1)
                        {
                            callee = clock;
                            clockCalled = true;
                            if (call.Arguments[0] is global::Trillium.Syntax.LiteralExpressionSyntax literal && literal.Value is string date)
                                dates.Add(date);
                        }
                        else if (call.Identifier.Text == "getMethods" && call.Arguments.Count == 0)
                        {
                            callee = methods;
                            ownBuiltins[i] = Math.Min(Saturated, ownBuiltins[i] + parameters);
                        }
                        if (callee >= 0)
                        {
                            callers[callee].Add((i, within));
                            waiting[i]++;
                        }
                        var catches = CatchingBuiltins.Contains(call.Identifier.Text); // counted by name alone, a function of the code's own too
                        if (catches) (ownBuiltins[i], within) = (Math.Min(Saturated, ownBuiltins[i] + 64), within + 1);
                        var signature = callee < 0 ? SignatureUnits(call.Identifier.Text) : 0;
                        ownBuiltins[i] = Math.Min(Saturated, ownBuiltins[i] + signature);
                        (anyCatches, anySigns) = (anyCatches || catches, anySigns || signature > 0);
                    }
                    foreach (var child in node.GetChildren())
                        pending.Push((child, within));
                }
            }
            // About twenty nodes for each date's branch: more than it holds.
            size[clock] = clockCalled ? 20 + 20L * dates.Count : 0;
            // Writing out one function and sorting it in costs about as much as laying out a thousand statements.
            size[methods] = 1_000L * (functions + 1);

            // Callees before callers; the two built-ins call nothing.
            var calls = new long[n + 2];
            var work = new long[n + 2];
            var slow = (long[])ownBuiltins.Clone();
            var ready = new Queue<int>(Enumerable.Range(0, n + 2).Where(i => waiting[i] == 0));
            var costed = 0;
            while (ready.Count > 0)
            {
                var i = ready.Dequeue();
                costed++;
                foreach (var (caller, within) in callers[i])
                {
                    calls[caller] = Math.Min(Saturated, calls[caller] + 1 + calls[i]);
                    work[caller] = Math.Min(Saturated, work[caller] + size[i] + work[i]);
                    // What it evaluates is evaluated within the arguments its call is in, too.
                    slow[caller] = Math.Min(Saturated, slow[caller] + slow[i] + Math.Min(Saturated / (PerCaughtNode * within + 1), size[i] + work[i]) * PerCaughtNode * within);
                    if (--waiting[caller] == 0) ready.Enqueue(caller);
                }
            }
            builtins = new(long.MaxValue, anyCatches, anySigns);
            if (costed < n + 2) return (long.MaxValue, long.MaxValue);

            // The body's own statements run together in one evaluation; each function is also an entry point.
            var globals = Enumerable.Range(0, n).Where(i => members[i] is global::Trillium.Syntax.GlobalStatementSyntax).ToList();
            long Entry(long[] cost) => Math.Max(
                globals.Aggregate(0L, (sum, i) => Math.Min(Saturated, sum + cost[i])),
                n == 0 ? 0 : Enumerable.Range(0, n).Max(i => cost[i]));
            builtins = new(Entry(slow), anyCatches, anySigns);
            return (Entry(calls), Entry(work));
        }

        /// <summary>
        /// Every contract body a transaction carries: each string value under a key read as "Data" in any letter case, in
        /// the payload's object or array shape. The payload is parsed as the code that runs the body parses it, so a key
        /// written with an escape (<c>"\u0044ata"</c>), in single quotes or bare is found too. Every value under such a
        /// key is returned, the same key written twice included (the payload is read token by token, so no copy is
        /// replaced by a later one), so a reader that takes the first, the last or another casing never runs a body the
        /// rules did not judge.
        /// </summary>
        internal static IEnumerable<string> CarriedContractBodies(string? txData)
        {
            var bodies = new List<string>();
            if (string.IsNullOrEmpty(txData)) return bodies;
            try
            {
                using var reader = new JsonTextReader(new StringReader(txData)) { DateParseHandling = DateParseHandling.None, MaxDepth = 64 };
                int? keyDepth = null; // the depth of the names of the payload's objects: 1 for an object, 2 for an array of them
                while (reader.Read())
                {
                    if (keyDepth == null)
                    {
                        if (reader.TokenType == JsonToken.Comment) continue;
                        if (reader.TokenType != JsonToken.StartObject && reader.TokenType != JsonToken.StartArray) break;
                        keyDepth = reader.TokenType == JsonToken.StartArray ? 2 : 1;
                        continue;
                    }
                    if (reader.TokenType == JsonToken.PropertyName && reader.Depth == keyDepth
                        && string.Equals((string?)reader.Value, "Data", StringComparison.OrdinalIgnoreCase)
                        && reader.Read() && reader.TokenType == JsonToken.String && reader.Value is string body && body.Length > 0)
                        bodies.Add(body);
                }
            }
            catch (Exception ex) when (ex is JsonException or FormatException or OverflowException or ArgumentException) { } // what was found before is judged
            return bodies;
        }

        /// <summary>The bodies as blocks below ContractBodyKeySpellingHeight were judged: under the exact text "Data" only.</summary>
        private static IEnumerable<string> CarriedContractBodiesBeforeKeySpelling(string? txData)
        {
            if (string.IsNullOrEmpty(txData) || !txData.Contains("\"Data\"")) yield break;
            JToken root;
            try { root = TextReads.TokenParse(txData); } catch (Exception ex) { VerifiedXCore.Data.StateData.IsOutOfMemory(ex); yield break; }
            var items = root is JArray arr ? arr.ToList() : new List<JToken> { root };
            foreach (var item in items)
                if (item is JObject obj && obj["Data"] is JValue v && v.Type == JTokenType.String && !string.IsNullOrEmpty((string?)v))
                    yield return (string)v!;
        }

        // ── NEW-28: legacy V1 vBTC (arbiter tokenization) is retired ────────────────────────────────────────────

        public const string VbtcV1RetiredMessage = "Legacy V1 vBTC is retired: V1 contracts cannot be created, transferred or withdrawn.";

        /// <summary>The contract functions that exist only for V1 vBTC (its ledger transfers and arbiter withdrawals).</summary>
        public static readonly string[] VbtcV1OnlyFunctions = { "TransferCoin()", "TransferCoinMulti()", "TokenizedWithdrawalRequest()", "TokenizedWithdrawalComplete()" };

        /// <summary>
        /// From Globals.VbtcV1RetirementHeight: no V1 withdrawal transaction, no V1-only function, and nothing that names an
        /// existing V1 contract (ownership transfer, sale, update, evolve, burn, ...). V1 balances stay frozen as recorded.
        /// Keys on the contract, not the transaction type: vBTC V2 uses TKNZ_TX and TKNZ_MINT too. Contract creations are
        /// checked separately (<see cref="VbtcV1Creation"/>) because that decompiles the submitted body.
        /// </summary>
        public static string? VbtcV1Frozen(Transaction tx, long height) => VbtcV1Frozen(tx, height, out _);

        internal static string? VbtcV1Frozen(Transaction tx, long height, out string? frozenUid)
        {
            frozenUid = null;
            if (tx == null || height < Globals.VbtcV1RetirementHeight) return null;
            if (tx.TransactionType == TransactionType.TKNZ_WD_ARB || tx.TransactionType == TransactionType.TKNZ_WD_OWNER)
                return VbtcV1RetiredMessage;
            var payload = SmartContractDeployBinding.ReadPayload(tx.Data, height);
            if (payload.Function != null && VbtcV1OnlyFunctions.Contains(payload.Function))
                return VbtcV1RetiredMessage;
            if (!string.IsNullOrEmpty(payload.ContractUID) && !WatchedVaultNeedsNoV1Read(tx, payload.ContractUID, height)
                && VBTCService.IsVbtcV1ContractHeader(SmartContractStateTrei.GetSmartContractHeader(payload.ContractUID)))
            {
                frozenUid = payload.ContractUID;
                return VbtcV1RetiredMessage;
            }
            return null;
        }

        /// <summary>
        /// From <see cref="Globals.ContractTextReadCountHeight"/> a vault the chain watches is not read to tell whether it is a
        /// V1 contract. It never is one: its creation was accepted with the TokenizationV2 feature and no other
        /// (<see cref="VbtcV2DkgAttestation"/>), and a vault's code never changes (<see cref="VaultCodeUnchanged"/>). Nor is it read
        /// to tell that it is a vault (VBTCService.IsKnownVault). So a transfer or withdrawal of it reads no code, takes none of the
        /// block's counted read work, and none is left out of a block for that. A bridge lock does read it, to tell an S3C vault, which
        /// is not counted: this read stays, and counts for it.
        /// </summary>
        private static bool WatchedVaultNeedsNoV1Read(Transaction tx, string uid, long height) =>
            tx.TransactionType != TransactionType.VBTC_V2_BRIDGE_LOCK && VBTCService.IsKnownVault(uid, height);

        /// <summary>
        /// From Globals.VbtcV1RetirementHeight a Mint() whose body declares the V1 Tokenization feature is refused. Decompiles
        /// the submitted body, so it runs after the signature check (VX-02 follow-up). A body that does not decompile is no V1
        /// contract to any reader, and the V1 functions are refused by name anyway.
        /// </summary>
        public static string? VbtcV1Creation(Transaction tx, long height)
        {
            if (tx == null || height < Globals.VbtcV1RetirementHeight) return null;
            var payload = SmartContractDeployBinding.ReadPayload(tx.Data, height);
            if (payload.Function != "Mint()" || string.IsNullOrEmpty(payload.Data)) return null;
            // As for a vault: code that is not timeless is never a V1 contract to any reader, and is not run to ask.
            if (height >= Globals.PathAuditRulesHeight && !ContractCodeIsTimeless(payload.Data)) return null;
            try { return VBTCService.DeclaresVbtcV1(VerifiedXCore.Models.SmartContracts.SmartContractMain.ReadCarriedInMemory(payload.Data)) ? VbtcV1RetiredMessage : null; }
            catch (Exception ex) when (ex is not VerifiedXCore.Data.NodeStateFaultException) { return null; }
        }

        // ── NEW-13: a transaction's Height is its block's height ────────────────────────────────────────────────

        // ── NEW-18: an unambiguous hash preimage ────────────────────────────────────────────────────────────────

        /// <summary>
        /// The hash preimage appends UnlockTime directly after Data with no separator (Transaction.GetHashPreimage), so
        /// digits can move between the two with the hash - and the signature - unchanged: Data null + UnlockTime 1790390189
        /// hashes like Data "1" + UnlockTime 790390189. UnlockTime drives a reserve transfer's settlement (and the 24h
        /// rule is not checked during block download), so a relaying peer could change it on syncing nodes. Honest
        /// transactions with an UnlockTime carry no Data or JSON Data; one whose Data ends in a digit is refused, which
        /// leaves exactly one reading of every preimage that has an UnlockTime.
        /// </summary>
        public static string? CanonicalPreimage(Transaction tx)
        {
            if (tx == null) return null;
            // Data | UnlockTime (a trailing '-' could also move and make the UnlockTime negative).
            if (tx.UnlockTime != null && !string.IsNullOrEmpty(tx.Data) && (char.IsDigit(tx.Data[^1]) || tx.Data[^1] == '-'))
                return "A transaction with an UnlockTime may not have Data ending in a digit or '-' (ambiguous hash).";
            // NEW-23: Amount | Fee. A whole-number Amount is written without a decimal point ("10"), so fee digits can move
            // into it: "10" + "0.00000602" re-splits as Amount "100.0000060" + Fee "2" - same hash and signature, ten times
            // the amount. Every such variant leaves a whole-number Fee; honest fees carry decimal places (8 by the fee
            // calculator), so a non-zero Fee without decimal places is refused.
            if (tx.Fee != 0M && ((decimal.GetBits(tx.Fee)[3] >> 16) & 0xFF) == 0)
                return "A non-zero fee must be written with decimal places (ambiguous hash).";
            return null;
        }

        /// <summary>
        /// Gives a transaction's Amount and Fee the spelling a block carries them in. A transaction's hash covers how
        /// the two are written, and Newtonsoft JSON, which carries blocks between nodes, writes a decimal that has no
        /// decimal places with one ("1" as "1.0", "0" as "0.0") and every other decimal as it is. The spelling it gives
        /// reads back the same from every serializer and store the node uses, so a transaction judged in it at
        /// admission hashes the same wherever a block takes it. The value does not change.
        /// </summary>
        internal static void SpellAsABlockCarriesIt(Transaction tx)
        {
            tx.Amount = AsWrittenInABlock(tx.Amount);
            tx.Fee = AsWrittenInABlock(tx.Fee);
        }

        /// <summary>A decimal as it reads after Newtonsoft JSON has written and read it.</summary>
        internal static decimal AsWrittenInABlock(decimal value) =>
            Newtonsoft.Json.JsonConvert.DeserializeObject<decimal>(Newtonsoft.Json.JsonConvert.SerializeObject(value));

        /// <summary>
        /// From Globals.FeeBelowOneVfxHeight a transaction's fee is below 1 VFX. Amount and Fee are joined in the hash with
        /// no separator, so trailing amount digits can move into the fee's whole part ("1.2345" + "0.00000602" hashes like
        /// "1.2" + "3450.00000602"): same hash and signature, and the sender's balance burned as fee. Every such variant
        /// gives a fee of 1 VFX or more (a decimal is never written with a leading zero), while the fee calculator's fee
        /// for the largest transaction is far below it. Private transactions hash otherwise. Null when the rule passes.
        /// </summary>
        public static string? FeeBelowOneVfx(Transaction tx, long height)
        {
            if (tx == null || height < Globals.FeeBelowOneVfxHeight) return null;
            if (VerifiedXCore.Privacy.PrivateTransactionTypes.IsPrivateTransaction(tx.TransactionType)) return null;
            return tx.Fee >= 1M ? "A transaction's fee must be below 1 VFX (ambiguous hash)." : null;
        }

        internal const string NonCanonicalAmountReason =
            "A transaction's Amount must be written as the shortest decimal with at least one digit after the point (for example 1.0, 1.5 or 0.0).";
        internal const string NonCanonicalFeeReason =
            "A transaction's Fee must be written as the shortest decimal with at least one digit after the point (for example 0.000006 or 0.0).";

        /// <summary>
        /// From Globals.CanonicalInputHeight a transaction's Amount and Fee are each written one way: the shortest decimal
        /// with at least one digit after the point. The hash covers how the two are written, and a decimal keeps the
        /// number of places it was read with, so "1", "1.0" and "1.00" were three spellings, and three hashes, of one
        /// amount. Judged on the value as it arrived, before admission gives it a block's spelling. A shield hashes its
        /// Amount as written but its Fee by value; the other private transactions hash neither, so only a shield's Amount
        /// is held to it among them. Null when the rule passes.
        /// </summary>
        public static string? CanonicalAmountAndFee(Transaction tx, long height)
        {
            if (tx == null || height < Globals.CanonicalInputHeight) return null;
            var isPrivate = VerifiedXCore.Privacy.PrivateTransactionTypes.IsPrivateTransaction(tx.TransactionType);
            if (isPrivate && !VerifiedXCore.Privacy.PrivateTransactionTypes.IsTransparentShield(tx.TransactionType)) return null;
            if (!IsCanonicalDecimal(tx.Amount)) return NonCanonicalAmountReason;
            if (!isPrivate && !IsCanonicalDecimal(tx.Fee)) return NonCanonicalFeeReason;
            return null;
        }

        /// <summary>
        /// Whether a decimal is written the one accepted way: with at least one place, and with no trailing zero unless
        /// that zero is its only place ("1.0", "1.5", "0.00002", "0.0"; not "1", "1.00" or "0.000006000"). Read from the
        /// decimal's scale and digits, never its value, since every spelling of a number has the same value.
        /// </summary>
        public static bool IsCanonicalDecimal(decimal value)
        {
            var bits = decimal.GetBits(value);
            var scale = (bits[3] >> 16) & 0xFF;
            if (scale == 0) return false;
            if (scale == 1) return true;
            var digits = ((System.Numerics.BigInteger)(uint)bits[2] << 64) | ((System.Numerics.BigInteger)(uint)bits[1] << 32) | (uint)bits[0];
            return !(digits % 10).IsZero;
        }

        /// <summary>The height a transaction this node builds now is judged for: the next block.</summary>
        public static long NextBlockHeight => (Globals.LastBlock?.Height ?? 0) + 1;

        /// <summary>
        /// The Amount or Fee this node writes into a transaction it builds for <paramref name="height"/>: from
        /// Globals.CanonicalInputHeight the canonical spelling of <paramref name="value"/>; below it
        /// <paramref name="legacy"/>, the value exactly as Core has always written it, decimal places included. Below the
        /// height nothing Core builds changes.
        /// </summary>
        public static decimal SpellForHeight(decimal value, decimal legacy, long height) =>
            height >= Globals.CanonicalInputHeight ? CanonicalDecimal(value) : legacy;

        /// <summary>As <see cref="SpellForHeight"/>, for a transaction built now (judged for the next block).</summary>
        public static decimal SpellForNextBlock(decimal value, decimal legacy) => SpellForHeight(value, legacy, NextBlockHeight);

        /// <summary>
        /// The one accepted spelling of a decimal (see <see cref="IsCanonicalDecimal"/>): its trailing zeros removed, and a
        /// whole number given one place. The value does not change. For transactions this node builds.
        /// </summary>
        public static decimal CanonicalDecimal(decimal value)
        {
            var shortest = value / 1.000000000000000000000000000000000m;
            return ((decimal.GetBits(shortest)[3] >> 16) & 0xFF) == 0 ? shortest + 0.0M : shortest;
        }

        // ── NEW-17: NFT sale amounts ─────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// A sale's price (SoldFor at Sale_Start/M_Sale_Start) and every payment its completion applies must be positive:
        /// the completion checks were lower-bound or upper-bound only (or absent), and a negative payment debited the
        /// buyer "negatively" and credited its recipient negatively - minting VFX or draining an arbitrary account.
        /// </summary>
        public static string? SaleAmounts(Transaction tx, long? height = null)
        {
            if (tx?.TransactionType != TransactionType.NFT_SALE || string.IsNullOrEmpty(tx.Data)) return null;
            try
            {
                var jobj = TextReads.ObjectParse(tx.Data);
                var function = jobj["Function"]?.ToObject<string?>();
                if (function == "Sale_Start()" || function == "M_Sale_Start()")
                {
                    var soldFor = jobj["SoldFor"]?.ToObject<decimal?>();
                    return soldFor is > 0M ? null : "Sale price must be greater than zero.";
                }
                foreach (var (p, _) in SameBlockDebitGuard.SalePaidTransactions(tx, height))
                    if (p.Amount <= 0M || p.Fee < 0M)
                        return "Every sale payment must have a positive amount and a non-negative fee.";
            }
            catch (Exception ex) { VerifiedXCore.Data.StateData.IsOutOfMemory(ex); }
            return null;
        }

        /// <summary>
        /// Every entry a sale completion carries has a non-negative amount and fee, paid or not. The buyer's balance is
        /// checked against the sum of all entries while the apply pays only the selected ones, so an entry that is never
        /// paid could lower that sum below what the apply takes (round 37). With every entry non-negative the sum is at
        /// least what is paid. Refused at admission at every height; in blocks from Globals.SaleCompleteContractRulesHeight. Null when
        /// the rule passes.
        /// </summary>
        public static string? SaleEntriesNonNegative(Transaction tx, long? blockHeight)
        {
            if (tx?.TransactionType != TransactionType.NFT_SALE || string.IsNullOrEmpty(tx.Data)) return null;
            if (blockHeight != null && blockHeight.Value < Globals.SaleCompleteContractRulesHeight) return null;
            List<Transaction>? entries = null;
            try { entries = TextReads.ObjectParse(tx.Data)["Transactions"]?.ToObject<List<Transaction>?>(); } catch (Exception ex) { VerifiedXCore.Data.StateData.IsOutOfMemory(ex); }
            if (entries == null) return null;
            foreach (var e in entries)
                if (e == null || e.Amount < 0M || e.Fee < 0M)
                    return "Every entry of a sale completion must have a non-negative amount and fee.";
            return null;
        }

        /// <summary>
        /// The completion functions a sale payment's Data names: the function of the completion that carries it, as every
        /// wallet writes it.
        /// </summary>
        private static readonly string[] SaleCompletionFunctions = { "Sale_Complete()", "M_Sale_Complete()" };

        /// <summary>
        /// Whether a sale completion's entry is a sale payment: an NFT_SALE transaction whose Data is an object naming a
        /// sale completion. Such an entry moves coin and nothing else, on the chain and in the wallets it pays. Never throws.
        /// </summary>
        public static bool IsSalePayment(Transaction? entry)
        {
            if (entry?.TransactionType != TransactionType.NFT_SALE || string.IsNullOrEmpty(entry.Data)) return false;
            try
            {
                var function = ConsensusData.ParseObjectNoDates(entry.Data)["Function"];
                return function?.Type == JTokenType.String && SaleCompletionFunctions.Contains((string?)function);
            }
            catch (Exception ex) { VerifiedXCore.Data.StateData.IsOutOfMemory(ex); return false; }
        }

        /// <summary>
        /// From Globals.SaleEntriesPaymentsOnlyHeight (the block's height; at admission the tip + 1) every entry a sale
        /// completion carries is a sale payment (<see cref="IsSalePayment"/>). The validator checks the entries' amounts,
        /// addresses and signatures, and each wallet an entry pays reads it as a transaction of its own type: an entry of
        /// any other type or function would be read by that wallet as something it never was. Null when the rule passes.
        /// </summary>
        public static string? SaleEntriesArePayments(IEnumerable<Transaction?>? entries, long height)
        {
            if (entries == null || height < Globals.SaleEntriesPaymentsOnlyHeight) return null;
            foreach (var e in entries)
                if (!IsSalePayment(e))
                    return "Every entry of a sale completion must be a sale payment.";
            return null;
        }

        // ── Fund-loss audit item 1 (freeze): no transaction from a frozen address ────────────────────────────────

        /// <summary>
        /// From Globals.AddressFreezeHeight a transaction whose sender is in Globals.FrozenAddresses is refused, whatever
        /// its type (an NFT sale's inner payments come from the same sender, so they are covered). Null when it passes.
        /// </summary>
        public static string? FrozenSender(Transaction tx, long height)
        {
            if (tx == null || height < Globals.AddressFreezeHeight || string.IsNullOrEmpty(tx.FromAddress)) return null;
            return Globals.FrozenAddresses.Contains(tx.FromAddress)
                ? $"Transactions from {tx.FromAddress} are frozen."
                : null;
        }

        /// <summary>
        /// From Globals.BlockWriteLimitHeight, while a reserve's Recover() goes on (ReserveRecovery): nothing is sent from the reserve,
        /// whatever its type, so what is not moved yet is out of reach of who holds its key; and no contract call names it as the one it
        /// is for, or by handing it more all the time anybody could keep its recovery going, and it frozen, for good.
        /// VFX and vBTC sent to it stay for another Recover(). Null when it passes.
        /// </summary>
        public static string? ReserveBeingRecovered(Transaction tx, long height) =>
            ReserveBeingRecovered(tx, height, ReserveRecovery.OpenOf, null);

        internal static string? ReserveBeingRecovered(Transaction tx, long height, Func<string?, ReserveRecovery?> openOf, Data.CandidateFacts? facts)
        {
            if (tx == null || height < Globals.BlockWriteLimitHeight) return null;
            if (openOf(tx.FromAddress) != null)
                return $"Reserve {tx.FromAddress} is being recovered: it sends nothing until all it holds has moved to its recovery address.";
            if (!ContractCallTypes.Contains(tx.TransactionType)) return null;
            foreach (var to in new[] { tx.ToAddress, facts == null ? CallRecipient(tx.Data) : facts.CallRecipient })
                if (openOf(to) != null)
                    return $"Reserve {to} is being recovered: no contract is handed to it until all it holds has moved to its recovery address.";
            return null;
        }

        /// <summary>The ToAddress a contract call names (an owner change of a token is dispatched by it, not by the transaction's own). Null when it names none.</summary>
        internal static string? CallRecipient(string? data)
        {
            if (string.IsNullOrEmpty(data)) return null;
            var root = BlockWriteLimit.Read(data);
            return ((root is JArray { Count: > 0 } calls ? calls[0] : root) as JObject)?["ToAddress"] is JValue { Value: string to } ? to : null;
        }

        // ── Fund-loss audit item 10: a reserve cannot send or burn fungible tokens ───────────────────────────────

        /// <summary>
        /// From Globals.ReserveTokenRulesHeight an FTKN_TX TokenTransfer() or TokenBurn() sent from a reserve (xRBX)
        /// address is refused: the transfer was whitelisted for reserves and got a Pending row, but the token apply moved
        /// the balance at once and neither CallBack() nor Recover() restores token accounts, so a stolen vault key emptied
        /// a reserve's tokens with no 24h window and no recovery; TokenMint() and TokenContractOwnerChange() likewise (re-audit). Other token functions (votes) are untouched. Null when
        /// the rule passes.
        /// </summary>
        public static string? ReserveTokenTransfer(Transaction tx, long height)
        {
            // Re-audit (9 Oct 2026): the apply and the validator dispatch TokenTransfer()/TokenBurn() by the Function in Data
            // for NFT_TX, SC_TX, TKNZ_TX and FTKN_TX alike, so the rule judges the function, not the TransactionType; and
            // Data may be the one-element array form the dispatchers also accept.
            if (tx == null || height < Globals.ReserveTokenRulesHeight || tx.TransactionType == TransactionType.TX
                || string.IsNullOrEmpty(tx.FromAddress) || !tx.FromAddress.StartsWith("xRBX") || string.IsNullOrEmpty(tx.Data))
                return null;
            var function = ContractFunctionOf(tx.Data);
            // Re-audit (9 Oct 2026): minting and handing over the token contract are the same kind of irreversible move.
            return function == "TokenTransfer()" || function == "TokenBurn()" || function == "TokenMint()" || function == "TokenContractOwnerChange()"
                || function == "TokenPause()" || function == "TokenBanAddress()"
                ? "A reserve account cannot send, burn or mint fungible tokens, hand over, pause or ban on a token contract: these moves are not deferred, callable back or recoverable."
                : null;
        }

        /// <summary>The contract Function named in a transaction's Data, whether Data is the object form or the one-element array form; null when neither.</summary>
        public static string? ContractFunctionOf(string? data)
        {
            if (string.IsNullOrWhiteSpace(data)) return null;
            try
            {
                var token = TextReads.TokenParse(data);
                if (token is JArray arr) token = arr.Count > 0 ? arr[0] : null;
                return token is JObject obj ? obj["Function"]?.ToObject<string?>() : null;
            }
            catch (Exception ex) { VerifiedXCore.Data.StateData.IsOutOfMemory(ex); return null; }
        }

        // ── NEW-16: a coinbase transaction is a plain reward/fee record ─────────────────────────────────────────

        public static bool IsCoinbase(Transaction tx) => tx?.FromAddress == "Coinbase_BlkRwd" || tx?.FromAddress == "Coinbase_TrxFees";

        /// <summary>
        /// Coinbase transactions skip VerifyTX, the debit guard and every per-type rule (only their count, amount and
        /// recipient are checked), yet StateData.UpdateTreis applied their TransactionType and Data like any other
        /// transaction: a winning producer could make its coinbase an FTKN_TX TokenTransfer() of a victim's tokens to
        /// itself, an NFT Transfer(), a vBTC transfer or a reserve function. Producers only ever build TX with no Data.
        /// NEW-25 (correction): Fee, Nonce and UnlockTime are pinned too (0, 0, none - true of every coinbase on mainnet to
        /// 6,891,066 and testnet to 999,745), so with the reward and recipient checks every value-bearing field of an
        /// ordinary coinbase is fixed without recomputing its hash.
        /// </summary>
        public static string? CoinbaseShape(Transaction tx) =>
            IsCoinbase(tx) && (tx.TransactionType != TransactionType.TX || !string.IsNullOrEmpty(tx.Data)
                               || tx.Fee != 0M || tx.Nonce != 0 || tx.UnlockTime != null)
                ? "A coinbase transaction must be a plain TX with no Data, fee, nonce or unlock time."
                : null;

        /// <summary>
        /// NEW-25: the merkle root is built from each transaction's STORED Hash, and only VerifyTX recomputes it - which
        /// coinbase and genesis transactions never pass through. Their contents were therefore bound to nothing: a peer
        /// serving blocks to a syncing node could change a coinbase's (or genesis transaction's) recipient, amount, type
        /// or Data while keeping its Hash, the merkle root, the block hash and every signature (e.g. the special block at
        /// 3,074,185 crediting 50,000,000 to an attacker). Producers build them with Build(), so the hash recomputes.
        /// NEW-25 (correction): applied to genesis and the special block only. Decimal scale does not survive storage and
        /// relay (Fee 0.00 stored as 0), so mainnet coinbases at 399,792 and 811,860-3,074,180 do not recompute although
        /// their values are right; ordinary blocks pin the coinbase values instead (CoinbaseShape + reward/recipient).
        /// </summary>
        public static string? ContentMatchesHash(Transaction tx) =>
            tx != null && (string.IsNullOrEmpty(tx.Hash) || tx.GetHash() != tx.Hash)
                ? $"Transaction {tx.Hash} content does not match its hash."
                : null;

        /// <summary>
        /// tx.Height is covered by neither the transaction hash nor the block hash, and the apply reads it (vBTC withdrawal
        /// escrow: EscrowAppliesTo(tx.Height), stored RequestBlockHeight). A producer or relaying peer could set an escrowed
        /// request's Height to 1 so it was applied as pre-escrow (no debit; burned later at COMPLETE without a balance
        /// check). Validation and apply therefore use the block's own height for every transaction. The field is
        /// overwritten rather than checked: mainnet history contains non-coinbase transactions with Height 0 (blocks
        /// 2,684,414-2,750,422), and refusing them stopped a sync from genesis (fifth review). From
        /// Globals.TransactionsAsWrittenHeight the rest of what the block's root leaves open is set with it.
        /// </summary>
        public static void NormalizeTransactionHeights(Block block)
        {
            if (block?.Transactions == null) return;
            foreach (var tx in block.Transactions)
                if (tx != null)
                {
                    tx.Height = block.Height;
                    Block.SetFieldsOutsideTheRoot(block.Height, tx);
                }
        }

        // ── NEW-10: contract UIDs are exact ─────────────────────────────────────────────────────────────────────

        /// <summary>Format of a NEW contract's UID: what every wallet generator produces (lowercase GUID hex, ':', a timestamp).</summary>
        public static readonly System.Text.RegularExpressions.Regex CreationUidFormat =
            new(@"^[0-9a-f]{1,64}:[0-9]{1,20}$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

        // Case-insensitive: Newtonsoft binds JSON keys to properties case-insensitively, so {"scuid": ...} reaches the SCUID
        // property of an input and must be inspected too (fourth review).
        private static readonly HashSet<string> UidFieldNames = new(StringComparer.OrdinalIgnoreCase) { "ContractUID", "SmartContractUID", "SCUID" };

        /// <summary>
        /// Contract records are looked up through LiteDB's default collation, which is culture-aware and ignores case and
        /// invisible characters: "ABC:1", "abc:1" and "a\u00ADbc:1" all resolve to one record, while every in-memory set,
        /// reserve pending total and duplicate guard compared the raw strings. So (a) a new contract's UID must have the
        /// generator format, which no two distinct values can alias under any collation, and (b) every UID a
        /// transaction names must equal the stored record's UID exactly when such a record exists.
        /// </summary>
        public static string? ContractUids(Transaction tx, long? height = null)
        {
            if (tx == null || string.IsNullOrEmpty(tx.Data)) return null;
            var at = height ?? ((Globals.LastBlock?.Height ?? 0) + 1);
            var created = CreatedContractUid(tx, at);
            if (created != null && !CreationUidFormat.IsMatch(created))
                return $"Contract UID '{created}' must be lowercase hex, ':' and digits.";
            var asciiFromHere = at >= Globals.PathAuditRulesHeight;
            // The format's "$" also matches before a final line break: "abc:1\n" was created, and from the rule below
            // every transaction naming it was refused, freezing what it held (fifth review, round 27).
            if (created != null && asciiFromHere && created.EndsWith('\n'))
                return $"Contract UID '{created}' must be lowercase hex, ':' and digits.";

            // From the path-audit rules a named UID is printable ASCII: whether the collation finds a stored record for one
            // with other characters (case pairs, characters it ignores) follows each machine's ICU or NLS tables, so the
            // refusal below differed by platform (fifth review, round 26).
            foreach (var uid in ReferencedContractUids(tx))
            {
                if (asciiFromHere && !uid.All(c => c >= 0x20 && c <= 0x7E))
                    return $"Contract UID '{uid}' must be plain ASCII.";
                if (uid == created) continue;
                var error = InexactReference(uid);
                if (error != null)
                    return error;
            }
            return null;
        }

        /// <summary>The reason <paramref name="uid"/> names a stored contract under a different spelling (case, invisible
        /// characters), or null when it is exact or names no contract.</summary>
        public static string? InexactReference(string uid) =>
            ReferenceSpelling(uid, SmartContractStateTrei.GetSmartContractHeader(uid)?.SmartContractUID);

        internal static string? ReferenceSpelling(string uid, string? stored) =>
            stored != null && !string.Equals(stored, uid, StringComparison.Ordinal)
                ? $"Contract UID '{uid}' does not match the stored contract '{stored}' exactly."
                : null;

        /// <summary>
        /// Multi-contract inputs must name distinct contracts, judged by the contract each one resolves to rather than
        /// its spelling: the lookup ignores case and invisible characters, so "abc:1" and "ABC:1" are one contract
        /// (MTI#13). Two spellings of one contract always include one that differs from the stored UID, which the
        /// exactness rule above already refuses, so this refuses nothing that rule admits.
        /// </summary>
        public static bool HasDuplicateContract(IEnumerable<string?> uids)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var uid in uids)
            {
                var resolved = string.IsNullOrEmpty(uid) ? "" : SmartContractStateTrei.GetSmartContractHeader(uid)?.SmartContractUID ?? uid;
                if (!seen.Add(resolved))
                    return true;
            }
            return false;
        }

        /// <summary>Every contract UID named in the transaction data (any depth), plus the debit keys (privacy payloads).</summary>
        public static HashSet<string> ReferencedContractUids(Transaction tx) => ReferencedContractUids(tx, anyValue: false);

        /// <summary>
        /// <see cref="ReferencedContractUids(Transaction)"/>, and with <paramref name="anyValue"/> also each contract field whose
        /// value is not a string (a number, an object), counted by its JSON text: a typed reader turns such a value into a
        /// UID and looks it up, though the lookups by name above pass over it.
        /// </summary>
        public static HashSet<string> ReferencedContractUids(Transaction tx, bool anyValue)
        {
            var uids = new HashSet<string>(StringComparer.Ordinal);
            try
            {
                var root = TextReads.TokenParse(tx.Data);
                foreach (var prop in (root as Newtonsoft.Json.Linq.JContainer)?.Descendants().OfType<Newtonsoft.Json.Linq.JProperty>() ?? Enumerable.Empty<Newtonsoft.Json.Linq.JProperty>())
                {
                    if (!UidFieldNames.Contains(prop.Name)) continue;
                    if (prop.Value.Type == Newtonsoft.Json.Linq.JTokenType.String)
                    {
                        var v = (string?)prop.Value;
                        if (!string.IsNullOrEmpty(v)) uids.Add(v);
                    }
                    else if (anyValue && prop.Value.Type != Newtonsoft.Json.Linq.JTokenType.Null)
                        uids.Add("\u0000" + prop.Value.ToString(Newtonsoft.Json.Formatting.None)); // apart from any string UID
                }
            }
            catch (Exception ex) { VerifiedXCore.Data.StateData.IsOutOfMemory(ex); }
            foreach (var (key, _) in SameBlockDebitGuard.GetDebits(tx))
                if (key.Kind != SameBlockDebitGuard.LedgerKind.Native)
                    uids.Add(key.ContractUid);
            return uids;
        }

        /// <summary>NEW-06: registers a block transaction's contract creation; the reason when its UID was already created in this block.</summary>
        public const string SameDepositAddressInBlock = "Another vault created in this block has the same deposit address.";

        public static string? RegisterCreationInBlock(Transaction tx, HashSet<string> createdInBlock, long height)
        {
            var uid = CreatedContractUid(tx, height);
            if (uid == null) return null;
            if (createdInBlock.Contains(uid)) return $"Duplicate creation of contract {uid} within block.";
            // One deposit address, one vault: the creation rule looks at the vaults already in state, so two
            // creations naming one address could share a block; the second would then be a vault the chain does not
            // watch, reading the first one's Bitcoin.
            if (height >= Globals.PathAuditRulesHeight && CreatedVaultDepositScript(tx, height) is { } script && !createdInBlock.Add("script:" + script))
                return SameDepositAddressInBlock;
            createdInBlock.Add(uid); // last: a creation that is refused, or cannot be read now, holds no UID in a producer's block
            return null;
        }

        /// <summary>A block carries a move (Transfer() or Burn()) and a sale of the same contract.</summary>
        public const string NftMoveAndSaleInBlock = "An NFT transfer or burn and a sale of the same contract within block";

        /// <summary>A block carries two moves (Transfer() or Burn()) of the same contract.</summary>
        public const string NftMovedTwiceInBlock = "Two transfers or burns of the same contract within block";

        /// <summary>
        /// The transaction types StateData runs a contract's functions for (UpdateTreis' dispatch). Only these move a
        /// contract by Transfer() or Burn(); the same text in another transaction's Data (a plain payment) does nothing.
        /// </summary>
        internal static readonly HashSet<TransactionType> ContractFunctionTypes = new()
        {
            TransactionType.NFT_TX, TransactionType.NFT_MINT, TransactionType.NFT_BURN,
            TransactionType.FTKN_MINT, TransactionType.FTKN_TX, TransactionType.FTKN_BURN,
            TransactionType.TKNZ_MINT, TransactionType.TKNZ_TX, TransactionType.TKNZ_BURN,
            TransactionType.SC_MINT, TransactionType.SC_TX, TransactionType.SC_BURN,
            TransactionType.VBTC_V2_CONTRACT_CREATE, TransactionType.TKNZ_WD_ARB, TransactionType.TKNZ_WD_OWNER,
        };

        /// <summary>The sale functions StateData runs for an NFT_SALE (UpdateTreis' sale dispatch); any other function does nothing.</summary>
        private static readonly HashSet<string> SaleFunctions = new(StringComparer.Ordinal)
        {
            "Sale_Start()", "M_Sale_Start()", "Sale_Complete()", "M_Sale_Complete()", "Sale_Cancel()",
        };

        /// <summary>Per-block register of the contracts a block moves (Transfer(), Burn()) and sells (NFT_SALE), and of the token votes it casts.</summary>
        public sealed class NftStepState
        {
            public readonly HashSet<string> Moves = new(StringComparer.OrdinalIgnoreCase);
            public readonly HashSet<string> Sales = new(StringComparer.OrdinalIgnoreCase);
            /// <summary>(holder, topic) pairs a block's TokenVoteTopicCast() calls vote for.</summary>
            public readonly HashSet<string> TokenVotes = new(StringComparer.Ordinal);
            /// <summary>The token contracts a block's TokenMint() calls mint.</summary>
            public readonly HashSet<string> TokenMints = new(StringComparer.OrdinalIgnoreCase);
            /// <summary>The senders of a block's registrations and heartbeats.</summary>
            public readonly HashSet<string> ValidatorSenders = new(StringComparer.Ordinal);
        }

        private static readonly System.Text.RegularExpressions.Regex AdnrNameGrammar =
            new(@"\A[a-z0-9-]+\z", System.Text.RegularExpressions.RegexOptions.CultureInvariant); // \z: "$" also matches before a final newline

        /// <summary>
        /// From Globals.AdnrNameGrammarHeight an AdnrCreate() name is lowercase a-z, 0-9 and '-', 1 to Globals.ADNRLimit
        /// characters, with no suffix (the chain adds ".vfx"): consensus checked only that a name was free, so a raw
        /// transaction registered empty, suffixed, markup or unbounded names. The wallet already builds names this way.
        /// Null when the name passes.
        /// </summary>
        public static string? AdnrNameError(string? name, long height)
        {
            if (height < Globals.AdnrNameGrammarHeight) return null;
            return !string.IsNullOrEmpty(name) && name.Length <= Globals.ADNRLimit && AdnrNameGrammar.IsMatch(name)
                ? null
                : $"A name is lowercase letters, digits and '-', 1 to {Globals.ADNRLimit} characters, with no suffix.";
        }

        /// <summary>
        /// From Globals.TokenMintRulesHeight a TokenMint() is refused on a paused contract (every other token function
        /// already is), with more decimals than the token's DecimalPlaces (the remainder could never be transferred), or
        /// when the supply or the holder's balance would overflow (the apply wrote the balance, then threw before the
        /// supply, so the two disagreed). Null when the mint passes.
        /// </summary>
        public static string? TokenMintRefusal(VerifiedXCore.Models.SmartContracts.TokenDetails details, decimal amount, decimal holderBalance, long height)
        {
            if (height < Globals.TokenMintRulesHeight) return null;
            if (details.IsPaused) return "Contract is paused. NO TXs may go through.";
            if (details.DecimalPlaces < 0 || decimal.Round(amount, Math.Min(details.DecimalPlaces, 28)) != amount)
                return $"A mint has at most {details.DecimalPlaces} decimal places, the token's.";
            if (amount > decimal.MaxValue - details.CurrentSupply || amount > decimal.MaxValue - holderBalance)
                return "A mint cannot take the supply or a balance past the largest amount.";
            return null;
        }

        /// <summary>Whether a block of <paramref name="transactionCount"/> transactions at <paramref name="height"/> is over the per-block cap (Globals.BlockTransactionCapHeight).</summary>
        public static bool OverTransactionCap(int transactionCount, long height) =>
            height >= Globals.BlockTransactionCapHeight && transactionCount > Globals.MaxTransactionsPerBlock;

        /// <summary>
        /// Whether a block with these transactions at <paramref name="height"/> carries more than a block may: transactions, withdrawals
        /// (<see cref="BlockWithdrawalCap"/>), or what they make every node write (<see cref="BlockWriteLimit"/>).
        /// </summary>
        public static bool OverTransactionCap(ICollection<Transaction> transactions, long height) =>
            OverTransactionCap(transactions.Count, height) || BlockWithdrawalCap.Over(transactions, height) || BlockWriteLimit.Over(transactions, height);

        /// <summary>
        /// What a producer may put after its coinbase in a block at <paramref name="height"/>: below the cap height
        /// everything, from it no more than the cap leaves room for, in the order given. The priority lane
        /// (MempoolSizeUtility.InPriorityLane) is counted first, so the cap does not cut it by where its sender sorts. A
        /// sender with a transaction cut has its later ones cut too, so no sender is left with a gap. Of withdrawals no more
        /// than a block may carry are taken first (<see cref="BlockWithdrawalCap.Within"/>), and of all no more than a block may
        /// make the nodes write (<see cref="BlockWriteLimit.Within"/>).
        /// </summary>
        public static List<Transaction> WithinTransactionCap(List<Transaction> afterCoinbase, int alreadyInBlock, long height)
        {
            afterCoinbase = BlockWriteLimit.Within(BlockWithdrawalCap.Within(afterCoinbase, height), height);
            var room = Math.Max(0, Globals.MaxTransactionsPerBlock - alreadyInBlock);
            if (height < Globals.BlockTransactionCapHeight || afterCoinbase.Count <= room)
                return afterCoinbase;
            var laneLeft = Math.Min(room, afterCoinbase.Count(MempoolSizeUtility.InPriorityLane));
            var othersLeft = room - laneLeft;
            var cutSenders = new HashSet<string>(StringComparer.Ordinal);
            var kept = new List<Transaction>();
            foreach (var tx in afterCoinbase)
            {
                var sender = ProposalCutSender(tx);
                var take = (sender == null || !cutSenders.Contains(sender))
                    && (MempoolSizeUtility.InPriorityLane(tx) ? laneLeft-- > 0 : othersLeft-- > 0);
                if (take) kept.Add(tx);
                else if (sender != null) cutSenders.Add(sender);
            }
            return kept;
        }

        /// <summary>
        /// The sender whose later transactions a proposal's cut leaves out with the one it cuts (so no nonce gap is left), or
        /// null when there is none to hold back: the Bitcoin attestation's transactions share one sender name and carry no
        /// nonce, and so do the ZK-authorized private ones (Privacy.PrivateTransactionTypes.CutSender). Node-local.
        /// </summary>
        internal static string? ProposalCutSender(Transaction tx) =>
            VerifiedXCore.Bitcoin.Attestation.BtcAttestTx.IsAttestationType(tx.TransactionType)
            || VerifiedXCore.Privacy.PrivateTransactionTypes.CutSender(tx) == null && VerifiedXCore.Privacy.PrivateTransactionTypes.IsZkAuthorizedPrivate(tx.TransactionType)
                ? null
                : tx.FromAddress ?? "";

        /// <summary>
        /// From <see cref="Globals.StoredBodyReadCountHeight"/> (the height being judged, ContractReadScope): adds a stored
        /// body's read work to the block's (ContractReadWork). Called only where the units are the same on every node: a read
        /// that runs each time it is asked, or one answered from a kept read with that read's units. From
        /// <see cref="Globals.StoredReadOncePerBlockHeight"/> the body with digest <paramref name="bodyDigest"/> counts once in a
        /// block when its answer is kept (<paramref name="onceKey"/>, with <paramref name="answer"/>; ContractReadWork.NoteFirstRead):
        /// a later read there takes the answer and runs nothing. A read whose answer is not kept (a sale's) counts every time.
        /// The body's length counts with its runs from <see cref="Globals.ContractTextReadCountHeight"/>, and always outside a
        /// block (admission). <paramref name="ofTheCode"/>: false for a read that a fault of this node ended, which says nothing of the
        /// code (<see cref="KnownRead"/>).
        /// </summary>
        internal static void CountStoredRead(VerifiedXCore.Trillium.ContractReadUnits read, string? onceKey = null, object? answer = null, bool ofTheCode = true)
        {
            if (VerifiedXCore.Trillium.ContractReadScope.Height is not long height || height < Globals.StoredBodyReadCountHeight) return;
            if (onceKey != null && ofTheCode) _storedReads.Set(onceKey, (read, answer));
            var units = read.Counted(text: ContractClock.BlockHeight == null || height >= Globals.ContractTextReadCountHeight);
            if (units <= 0) return;
            if (onceKey != null && height >= Globals.StoredReadOncePerBlockHeight) VerifiedXCore.Trillium.ContractReadWork.NoteFirstRead(onceKey, units, answer);
            else VerifiedXCore.Trillium.ContractReadWork.Note(units);
        }

        /// <summary>
        /// Counts a stored body the V1 check only parsed (its code is not timeless, so it is not run to ask), by its length and its
        /// parse (<see cref="ParseUnits"/>), once in a block (<see cref="CountStoredRead"/>).
        /// </summary>
        internal static void CountParsedOnly(string body, string bodyDigest) =>
            CountStoredRead(new VerifiedXCore.Trillium.ContractReadUnits(0, BodyTextUnits(body, bodyDigest)), ParsedKey(bodyDigest), false);

        /// <summary>The key a block keeps a parsed-only body under (<see cref="CountParsedOnly"/>).</summary>
        private static string ParsedKey(string bodyDigest) => "text|" + bodyDigest;

        /// <summary>Whether a stored read judged now is read once in its block (<see cref="Globals.StoredReadOncePerBlockHeight"/>).</summary>
        internal static bool StoredReadOnce() =>
            VerifiedXCore.Trillium.ContractReadScope.Height is long height && height >= Globals.StoredBodyReadCountHeight && height >= Globals.StoredReadOncePerBlockHeight;

        /// <summary>The key a block keeps the V1 check's answer for a timeless body under (<see cref="CountStoredRead"/>).</summary>
        internal static string V1ReadKey(string bodyDigest) => "v1|" + bodyDigest;

        /// <summary>
        /// The stored body a sale completion reads (TransactionValidatorService.VerifyTX), counted toward the block's read work
        /// from <see cref="Globals.StoredBodyReadCountHeight"/>. Read every time it is asked, with no cache.
        /// </summary>
        internal static SmartContractMain? ReadSoldContract(string? contractData)
        {
            var read = SmartContractMain.GenerateSmartContractInMemory(contractData!, out var units);
            CountStoredRead(units);                                             // nothing kept: read and counted every time
            return read;
        }

        /// <summary>
        /// The stored-body read work a block counts for <paramref name="tx"/> at <paramref name="height"/>, for the producer's
        /// choice (<see cref="WithinContractReadBudget"/>): the same reads (the rewrite rules' features of the stored body and a
        /// sale completion's body) under the same clock and read budget, so the same units the block's judgment counts.
        /// long.MaxValue when a read is stopped or fails, so the transaction is left for a later block.
        /// </summary>
        internal static long StoredReadUnitsAsJudged(Transaction tx, long height)
        {
            // An attestation transaction is judged before any of these reads (VerifyTX), so it counts none (MayReadContractCode).
            if (VerifiedXCore.Bitcoin.Attestation.BtcAttestTx.IsAttestationType(tx.TransactionType)) return 0;
            try
            {
                using var work = VerifiedXCore.Trillium.ContractReadWork.Begin();
                using var reads = VerifiedXCore.Trillium.ContractReadScope.Begin(height);
                using var asInItsBlock = ContractClock.BlockHeight == null ? ContractClock.ForBlock(null, height) : null; // counted as a block's, not as admission's
                RoyaltyUnchangedByRewrite(tx, height);
                EvolutionNeedsAnEvolvingContract(tx, height);
                VbtcV1Frozen(tx, height);                                       // reads a named contract's stored code to tell a V1 one
                if (tx.TransactionType == TransactionType.NFT_SALE && tx.Data != null)
                {
                    var jobj = ConsensusData.ParseObjectNoDates(tx.Data, height);
                    var function = (string?)jobj["Function"];
                    // The sold contract's code is read from its header: the full state builds every ledger row a vault
                    // has, which sizing the read does not need.
                    if ((function == "Sale_Complete()" || function == "M_Sale_Complete()")
                        && jobj["ContractUID"]?.ToObject<string?>() is { } uid
                        && SmartContractStateTrei.GetSmartContractHeader(uid) is { } sold)
                        ReadSoldContract(sold.ContractData);
                }
                return reads.Stopped != null ? long.MaxValue : work.Units;
            }
            catch { return long.MaxValue; }
        }

        /// <summary>
        /// Whether judging <paramref name="tx"/> at <paramref name="height"/> may read contract code the block's read allowance
        /// counts: it carries a contract body, or it is a sale completion or a rewrite or evolution of a stored body
        /// (<see cref="StoredReadUnitsAsJudged"/>). A vote, a name registration or a payment with data reads none. One whose data
        /// cannot be read is taken as reading (the producer then leaves it for a later block, never takes more than fits).
        /// </summary>
        internal static bool MayReadContractCode(Transaction tx, long height)
        {
            if (tx?.Data == null || VerifiedXCore.Privacy.PrivateTransactionTypes.IsPrivateTransaction(tx.TransactionType)
                || VerifiedXCore.Bitcoin.Attestation.BtcAttestTx.IsAttestationType(tx.TransactionType)) return false;
            try
            {
                if (CarriedContractBodies(tx.Data).Any()) return true;
                if (tx.TransactionType == TransactionType.NFT_SALE) return true;
                var payload = SmartContractDeployBinding.ReadPayload(tx.Data, height);
                // From StoredBodyReadCountHeight one naming a stored contract may read its code to tell a V1 contract (VbtcV1Frozen).
                if (height >= Globals.StoredBodyReadCountHeight && height >= Globals.VbtcV1RetirementHeight && !string.IsNullOrEmpty(payload.ContractUID)
                    && !WatchedVaultNeedsNoV1Read(tx, payload.ContractUID, height)) return true;
                var function = payload.Function;
                return function != null && (ContractRewritingFunctions.Contains(function) || EvolutionFunctions.Contains(function));
            }
            catch { return true; }
        }

        /// <summary>
        /// Whether judging <paramref name="tx"/> runs contract code in the dispatch by its function too, not only in the rules
        /// before it: a creation's body, a sold contract's, and that of a V1 vBTC contract whose coins move. None of these waits
        /// on the network there.
        /// </summary>
        internal static bool DispatchReadsContractCode(Transaction tx, long height)
        {
            if (tx?.Data == null) return false;
            if (tx.TransactionType == TransactionType.NFT_SALE || CreatedContractUid(tx, height) != null) return true;
            return SmartContractDeployBinding.ReadPayload(tx.Data, height).Function is "TransferCoin()" or "TransferCoinMulti()";
        }

        /// <summary>Whether the dispatch asks of the contracts <paramref name="tx"/> names whether they are vBTC V2 vaults.</summary>
        internal static bool DispatchAsksWhetherVaults(Transaction tx, long height) =>
            tx.TransactionType.ToString().StartsWith("VBTC_V2_", StringComparison.Ordinal)
            || (tx.Data != null && SmartContractDeployBinding.ReadPayload(tx.Data, height).Function == "TransferVBTCV2()");

        /// <summary>The contracts <paramref name="tx"/> names whose code this node has yet to read to tell whether they are vBTC V2 vaults.</summary>
        internal static List<SmartContractHeader> VaultChecksToRead(Transaction tx) =>
            tx?.Data == null || VerifiedXCore.Privacy.PrivateTransactionTypes.IsPrivateTransaction(tx.TransactionType)
                || VerifiedXCore.Bitcoin.Attestation.BtcAttestTx.IsAttestationType(tx.TransactionType)
                ? new List<SmartContractHeader>()
                : ReferencedContractUids(tx).Select(SmartContractStateTrei.GetSmartContractHeader)
                    .Where(header => header != null && !string.IsNullOrEmpty(header.ContractData) && !VBTCService.VaultAnswerKept(header)).ToList()!;

        /// <summary>
        /// From <see cref="Globals.StoredReadOncePerBlockHeight"/>, for the producer's pass over its pool: whether judging
        /// <paramref name="tx"/> adds no read work to the block being chosen. It carries no contract body, it is no sale and no
        /// rewrite or evolution (whose reads are their own), and the contract it names, whose code the V1 check reads, is one
        /// the open block scope has read already. Read from the contract's header, nothing run. The producer's final choice
        /// (<see cref="WithinContractReadBudget"/>) counts it exactly.
        /// </summary>
        internal static bool ReadsOnlyCountedBodies(Transaction tx, long height)
        {
            if (height < Globals.StoredReadOncePerBlockHeight || tx?.Data == null || tx.TransactionType == TransactionType.NFT_SALE) return false;
            try { return ReadsOnlyCountedBodies(height, StoredBodyNamedBy(tx, height)); }
            catch { return false; }
        }

        /// <summary>
        /// The stored contract whose body <paramref name="tx"/> would read, from its text alone, for <see cref="ReadsOnlyCountedBodies(Transaction, long)"/>:
        /// null when it carries a body, rewrites or evolves a contract, or names none.
        /// </summary>
        internal static string? StoredBodyNamedBy(Transaction tx, long height)
        {
            if (tx?.Data == null || tx.TransactionType == TransactionType.NFT_SALE) return null;
            if (CarriedContractBodies(tx.Data).Any()) return null;
            var payload = SmartContractDeployBinding.ReadPayload(tx.Data, height);
            if (payload.Function != null && (ContractRewritingFunctions.Contains(payload.Function) || EvolutionFunctions.Contains(payload.Function))) return null;
            return string.IsNullOrEmpty(payload.ContractUID) ? null : payload.ContractUID;
        }

        /// <summary><see cref="ReadsOnlyCountedBodies(Transaction, long)"/> for the stored contract its text names (<see cref="StoredBodyNamedBy"/>).</summary>
        internal static bool ReadsOnlyCountedBodies(long height, string? storedUid)
        {
            if (height < Globals.StoredReadOncePerBlockHeight || storedUid == null) return false;
            try
            {
                return SmartContractStateTrei.GetSmartContractHeader(storedUid) is { ContractData: { Length: > 0 } body }
                    && BodyDigest(body) is var digest
                    && (VerifiedXCore.Trillium.ContractReadWork.IsCounted(V1ReadKey(digest)) || VerifiedXCore.Trillium.ContractReadWork.IsCounted(ParsedKey(digest)));
            }
            catch { return false; }
        }

        public const string CarriedReadOverBudget = "The contract code the block's transactions carry costs more to read than a block may";

        /// <summary>
        /// At admission, from <see cref="Globals.ContractBlockReadBudgetHeight"/>: why one transaction's carried-body read work
        /// of <paramref name="units"/> is more than a block's producer takes (nine tenths of the cap,
        /// <see cref="WithinContractReadBudget"/>); null when it is not. Admitted up to the whole cap, one between the two was
        /// never taken into a block and was verified again on every block until it aged out. Blocks keep the whole cap.
        /// </summary>
        public static string? CarriedReadOverAdmissionRoom(long units, long height) =>
            height >= Globals.ContractBlockReadBudgetHeight && units > Globals.MaxBlockContractReadWork / 10 * 9
                ? $"{CarriedReadOverBudget}: {units} units, at most {Globals.MaxBlockContractReadWork / 10 * 9} for one transaction to be admitted (a block's producer takes nine tenths of {Globals.MaxBlockContractReadWork})."
                : null;

        /// <summary>
        /// At admission: why <paramref name="tx"/>, whose carried bodies counted <paramref name="carried"/> units, would never be
        /// taken into a block with the stored code its judgment reads (<see cref="CarriedReadOverAdmissionRoom"/>), or null.
        /// Compared with its carried bodies alone, a rewrite that fits by itself and not with the body it replaces was admitted,
        /// and was verified again for every block until it aged out. <paramref name="units"/> is what a producer counts for it
        /// (<see cref="WithinContractReadBudget"/>).
        /// </summary>
        internal static string? BlockReadRefusal(Transaction tx, long carried, long height, out long units)
        {
            units = carried;
            if (height >= Globals.ContractBlockReadBudgetHeight && height >= Globals.StoredBodyReadCountHeight)
            {
                using var asInABlock = VerifiedXCore.Trillium.ContractReadWork.BeginBlock(); // each stored body once
                units = VerifiedXCore.Trillium.ContractReadWork.Add(carried, StoredReadUnitsAsJudged(tx, height));
            }
            return CarriedReadOverAdmissionRoom(units, height);
        }

        /// <summary>
        /// From <see cref="Globals.ContractBlockReadBudgetHeight"/>: why carried-body read work of <paramref name="units"/>
        /// (one transaction's, or a block's so far) is more than a block at <paramref name="height"/> may hold; null when it is not.
        /// </summary>
        public static string? CarriedReadOverBlockBudget(long units, long height) =>
            height >= Globals.ContractBlockReadBudgetHeight && units > Globals.MaxBlockContractReadWork
                ? $"{CarriedReadOverBudget}: {units} units, at most {Globals.MaxBlockContractReadWork}."
                : null;

        /// <summary>
        /// The producer's choice of a block's transactions after <see cref="WithinTransactionCap"/>: from
        /// <see cref="Globals.ContractBlockReadBudgetHeight"/> those carrying contract bodies are taken in order while the
        /// read work they carry stays within nine tenths of <see cref="Globals.MaxBlockContractReadWork"/>, each read as the
        /// block will judge it (its clock, the block's height). A sender with one left out has its later ones left out too,
        /// so no nonce gap is left; what is left out stays in the pool for a later block. The tenth spare covers the block's
        /// clock being read differently here (the producer passes the block's own timestamp).
        /// </summary>
        public static List<Transaction> WithinContractReadBudget(List<Transaction> chosen, long height, long? blockTimestamp = null)
        {
            if (height < Globals.ContractBlockReadBudgetHeight) return chosen;
            var room = Globals.MaxBlockContractReadWork / 10 * 9;
            long used = 0;
            var cutSenders = new HashSet<string>(StringComparer.Ordinal);
            var kept = new List<Transaction>();
            using var clock = ContractClock.ForBlock(blockTimestamp ?? VerifiedXCore.Utilities.TimeUtil.GetTime(), height);
            // As block validation sums it: a stored body's read counts once in the block (StoredReadOncePerBlockHeight).
            using var block = VerifiedXCore.Trillium.ContractReadWork.BeginBlock();
            foreach (var tx in chosen)
            {
                var sender = ProposalCutSender(tx);
                if (sender != null && cutSenders.Contains(sender)) continue;
                using var txReads = VerifiedXCore.Trillium.ContractReadWork.Begin();
                long units = 0;
                // Read as validation reads it: a key spelled with escapes carries a body too. A private transaction's Data is
                // its payload, which block validation never reads as a contract body: it costs nothing here either.
                if (tx.Data != null && !VerifiedXCore.Privacy.PrivateTransactionTypes.IsPrivateTransaction(tx.TransactionType))
                {
                    using var work = VerifiedXCore.Trillium.ContractReadWork.Begin();
                    try
                    {
                        ContractBodyAllowed(tx, height, inBlock: true);
                        units = work.Units;
                    }
                    // What it costs is not known here now: left for a later block, as with stored code that cannot be read (StoredReadUnitsAsJudged).
                    catch (Exception ex) when (VerifiedXCore.Data.StateData.IsNodeLocalFault(ex)) { units = long.MaxValue; }
                }
                // The stored bodies its judgment reads count too (StoredBodyReadCountHeight).
                if (height >= Globals.StoredBodyReadCountHeight && tx.Data != null && !VerifiedXCore.Privacy.PrivateTransactionTypes.IsPrivateTransaction(tx.TransactionType))
                {
                    var stored = StoredReadUnitsAsJudged(tx, height);
                    units = stored == long.MaxValue || units > long.MaxValue - stored ? long.MaxValue : units + stored;
                }
                if (units > 0 && (units > room || used + units > room))
                {
                    txReads.GiveBackBodies();                                   // not in the block: a later one reading them counts them
                    if (sender != null) cutSenders.Add(sender);
                    continue;
                }
                used += units;
                kept.Add(tx);
            }
            return kept;
        }

        public const string TokenMintedTwiceInBlock = "A block carries one TokenMint() per token contract";

        public const string ValidatorTxTwiceInBlock = "A block carries one registration or heartbeat per sender";

        public const string TokenVotedTwiceInBlock = "A block carries one token vote per holder and topic";

        /// <summary>
        /// The (holder, topic) a TokenVoteTopicCast() votes for, read as its apply reads it at <paramref name="height"/> (a
        /// date-shaped topic id as its text from DataDatesAsTextHeight); null for any other transaction.
        /// </summary>
        public static string? TokenVoteKey(Transaction tx, long height)
        {
            if (tx?.Data == null || !ContractFunctionTypes.Contains(tx.TransactionType)) return null;
            try
            {
                var jobj = ConsensusData.ParseObjectNoDates(tx.Data, height);
                if ((string?)jobj["Function"] != "TokenVoteTopicCast()") return null;
                var holder = jobj["FromAddress"]?.ToObject<string?>();
                var topic = jobj["TopicUID"]?.ToObject<string?>();
                return string.IsNullOrEmpty(holder) || string.IsNullOrEmpty(topic) ? null : $"{holder}\u001d{topic}";
            }
            catch (Exception ex) when (ex is Newtonsoft.Json.JsonException || ex is ArgumentException || ex is FormatException || ex is InvalidCastException)
            {
                return null;
            }
        }

        /// <summary>
        /// From PathAuditRulesHeight one contract is either moved or sold within a block, not both, and from
        /// OneMovePerContractHeight it is moved at most once. Each is judged against
        /// the owner before the block, so an owner's Transfer() to B and its own M_Sale_Start to an accomplice both passed
        /// in one block: B then owned an NFT locked into the sale A set up, at A's price. Honest blocks never pair them: a
        /// transfer or burn needs the contract unlocked, and a sale's completion or cancel needs it locked.
        /// With <paramref name="register"/> false it is only asked: <paramref name="state"/> stays as it is.
        /// </summary>
        public static string? RegisterNftStepInBlock(Transaction tx, NftStepState state, long height, bool register = true) =>
            RegisterNftStepInBlock(tx, state, height, register, NftStepTextOf(tx, height));

        /// <summary>What <see cref="RegisterNftStepInBlock(Transaction, NftStepState, long, bool)"/> reads of a transaction's text, read once.</summary>
        internal sealed record NftStepText(string? VoteKey, (string? Function, string? ContractUID) Dispatched, bool ScRead, string? ScUid, string? ScFunction);

        /// <summary>Reads <see cref="NftStepText"/> from <paramref name="tx"/>'s Data at <paramref name="height"/>.</summary>
        internal static NftStepText NftStepTextOf(Transaction tx, long height)
        {
            var voteKey = height >= Globals.VoteTopicRulesHeight ? TokenVoteKey(tx, height) : null;
            var dispatched = height >= Globals.TokenMintRulesHeight && ContractFunctionTypes.Contains(tx.TransactionType) ? DispatchedCall(tx.Data, height) : (null, null);
            var (ok, _, uid, function, _) = height >= Globals.PathAuditRulesHeight || height >= Globals.OneMovePerContractHeight
                ? TransactionUtility.GetSCTXFunctionAndUID(tx) : (false, false, null, null, null);
            return new NftStepText(voteKey, dispatched, ok, uid, function);
        }

        /// <summary><see cref="RegisterNftStepInBlock(Transaction, NftStepState, long, bool)"/> from its text read once (<see cref="NftStepTextOf"/>).</summary>
        internal static string? RegisterNftStepInBlock(Transaction tx, NftStepState state, long height, bool register, NftStepText text)
        {
            bool First(HashSet<string> taken, string key) => register ? taken.Add(key) : !taken.Contains(key);
            // From CsReportV3RulesHeight one registration or heartbeat per sender in a block: each is judged against the
            // blocks before it (TransactionValidatorService.ValidatorTxRateRefusal), so a block could carry any number from
            // one address, each rewriting the epoch's signer-set row.
            if (height >= Globals.CsReportV3RulesHeight
                && (tx.TransactionType == TransactionType.VBTC_V2_VALIDATOR_REGISTER || tx.TransactionType == TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT))
                return First(state.ValidatorSenders, tx.FromAddress ?? "") ? null : $"{ValidatorTxTwiceInBlock}: {tx.FromAddress}";
            // From VoteTopicRulesHeight one TokenVoteTopicCast() per (holder, topic) in a block: each was judged against
            // the votes stored before the block, and the apply counts every one, so two raised the tally by two while one
            // vote row was kept.
            if (height >= Globals.VoteTopicRulesHeight && text.VoteKey is { } voteKey)
                return First(state.TokenVotes, voteKey) ? null : $"{TokenVotedTwiceInBlock}: {voteKey.Replace('\u001d', '/')}";
            // From TokenMintRulesHeight one TokenMint() per contract in a block: each is judged against the supply and
            // balance before the block, so a second could overflow at apply after the first (balance written, supply not).
            if (height >= Globals.TokenMintRulesHeight && ContractFunctionTypes.Contains(tx.TransactionType)
                && text.Dispatched is { Function: "TokenMint()", ContractUID: { Length: > 0 } mintedUid })
                return First(state.TokenMints, mintedUid) ? null : $"{TokenMintedTwiceInBlock}: {mintedUid}";
            var moveOrSale = height >= Globals.PathAuditRulesHeight;
            var oneMove = height >= Globals.OneMovePerContractHeight;
            if (!moveOrSale && !oneMove) return null;
            var (ok, uid, function) = (text.ScRead, text.ScUid, text.ScFunction);
            if (!ok) return null;
            // A sale, like a move, is one the chain runs: an NFT_SALE carrying another function does nothing, and
            // registering it let anyone crowd an owner's transfer or burn out of a block.
            var isSale = tx.TransactionType == TransactionType.NFT_SALE;
            if (isSale && !SaleFunctions.Contains(function)) return null;
            // A move is a Transfer() or Burn() the chain runs: a payment that only carries that text in its Data moves
            // nothing, and registering it let anyone crowd an owner's sale out of a block.
            if (!isSale && (!ContractFunctionTypes.Contains(tx.TransactionType) || (function != "Transfer()" && function != "Burn()"))) return null;
            uid = SmartContractStateTrei.GetSmartContractState(uid)?.SmartContractUID ?? uid;
            if (moveOrSale && (isSale ? state.Moves : state.Sales).Contains(uid)) return $"{NftMoveAndSaleInBlock}: {uid}";
            // From OneMovePerContractHeight a contract is moved once per block: each move was judged against the owner
            // before the block, so an owner's second Transfer() (or a Burn()) undid a confirmed one. The type-pair check
            // in ValidateBlock missed pairs such as FTKN_TX beside FTKN_BURN.
            if (!isSale && oneMove && state.Moves.Contains(uid)) return $"{NftMovedTwiceInBlock}: {uid}";
            if (register) (isSale ? state.Sales : state.Moves).Add(uid);
            return null;
        }

        #region Time in block validation

        /// <summary>
        /// How far a block's timestamp may be from the moment its producer chose its transactions. A producer chooses
        /// by its own clock (admission) and stamps the block a moment later, or one second after the block before it
        /// when that one is ahead of its clock; every time rule is this much easier in a block than at admission, so
        /// that what a producer chose by its clock always stands in its block.
        /// </summary>
        public const int BlockTimeMarginSeconds = 300;

        /// <summary>
        /// The time a block's transactions are judged at. Block validation read the clock of the node doing it: a
        /// transaction at the edge of an hour old, a reserve send at the edge of its 24 hours or a recovery signature at
        /// the edge of its ten minutes was valid on one node and not on the next, and none of it was checked at all by a
        /// node reading the same block a day later. From Globals.PathAuditRulesHeight a block's transactions are judged
        /// by the block's own timestamp, the same on every node whenever it reads the block. Null: the node's clock
        /// (admission to the mempool, and blocks before the height).
        /// </summary>
        public static long? BlockTime(long? blockHeight, long? blockTimestamp)
            => blockHeight != null && blockTimestamp != null && blockHeight.Value >= Globals.PathAuditRulesHeight ? blockTimestamp : null;

        /// <summary>
        /// "Now" for a rule that is easier the earlier now is (an age limit, a deadline, a minimum time ahead): the
        /// block's timestamp less the margin in a block, the clock otherwise.
        /// </summary>
        public static long NowForAgeRules(long? blockTime) => blockTime != null ? blockTime.Value - BlockTimeMarginSeconds : TimeUtil.GetTime();

        /// <summary>"Now" for a rule that is easier the later now is (a wait that must have passed).</summary>
        public static long NowForWaitRules(long? blockTime) => blockTime != null ? blockTime.Value + BlockTimeMarginSeconds : TimeUtil.GetTime();

        /// <summary>A transaction's timestamp against its block's: not older than the age limit, not further ahead than the skew, each with the margin.</summary>
        public static bool TimestampOutsideItsBlock(Transaction tx, long blockTime)
            => blockTime - tx.Timestamp > Globals.MaxTxAgeSeconds + BlockTimeMarginSeconds
            || tx.Timestamp - blockTime > Globals.MaxFutureSkewSeconds + BlockTimeMarginSeconds;

        public const string TimestampOutsideItsBlockMessage = "The timestamp of this transaction is too far from its block's.";

        public const string AgedRequestProducerMessage = "A withdrawal request older than its block allows is valid only in a block produced by a holder of a share of its vault's key.";

        /// <summary>
        /// How old a withdrawal request may be in a key holder's block. An automatic rewind reaches at most the oldest
        /// snapshot (about a thousand blocks), and the validator that holds the request tells its operator after three days
        /// (SignedRequestCarry.ReportAfterSeconds): past this a signed request is as expired as any other transaction.
        /// </summary>
        public const long AgedRequestMaxAgeSeconds = 4 * 24 * 60 * 60;

        /// <summary>
        /// Whether the rule for a withdrawal request past the age limit applies at a height: from the activation height,
        /// and never below the height from which a block's transactions are judged by the block's own timestamp
        /// (<see cref="BlockTime"/>): below it block validation reads each node's clock, and what one node holds.
        /// </summary>
        public static bool AgedRequestRuleActive(long height) => height >= Globals.VreeActivationHeight && height >= Globals.PathAuditRulesHeight;

        /// <summary>
        /// Why a transaction older than its block allows is still not valid in the block, or null when it is (from
        /// Globals.VreeActivationHeight, a vBTC withdrawal request only). A validator gives its share for a withdrawal for
        /// good: the Bitcoin transaction stays payable, so a request it signed for is put back on the chain a rewind left
        /// it off (Bitcoin.FROST.SignedRequestCarry) however old the request has become by then. Nobody else can show what
        /// was signed, so the block must be produced by a holder of a share of the key of one of the request's vaults: an
        /// old request is not mined on anybody else's say-so. A request that already has a mined row is refused: the age
        /// rule is what bounds the replay guard (TxHashGuard), so a request past it needs its own. Every other
        /// transaction, a request ahead of its block and one older than <see cref="AgedRequestMaxAgeSeconds"/> keep the
        /// rule as it was.
        /// </summary>
        public static string? AgedWithdrawalRequestRefusal(Transaction tx, long? blockHeight, long blockTime, string? blockValidator)
        {
            if (tx.TransactionType != TransactionType.VBTC_V2_WITHDRAWAL_REQUEST || blockHeight == null || !AgedRequestRuleActive(blockHeight.Value))
                return TimestampOutsideItsBlockMessage;
            if (tx.Timestamp - blockTime > Globals.MaxFutureSkewSeconds + BlockTimeMarginSeconds || blockTime - tx.Timestamp > AgedRequestMaxAgeSeconds)
                return TimestampOutsideItsBlockMessage;
            if (string.IsNullOrEmpty(blockValidator) || !HoldsWithdrawalKey(tx, blockValidator))
                return AgedRequestProducerMessage;
            return VBTCWithdrawalRequest.MinedRowRefusal(tx.Hash);
        }

        internal static bool HoldsWithdrawalKey(Transaction tx, string address)
        {
            if (string.IsNullOrEmpty(address)) return WithdrawalKeyHolders(tx).Contains(address);
            foreach (var (scUid, _) in VBTCService.GetVbtcV2WithdrawalOutflows(tx))
            {
                if (Bitcoin.Attestation.BtcVaultKeys.KeyHolderIndex.HoldsIn(scUid, address, Bitcoin.Attestation.BtcAttestStore.Db)) return true;
                if (VBTCService.IsKnownVault(scUid, VBTCService.RuleHeight)) continue;
                if (VBTCChainView.GetVault(scUid)?.Feature.ValidatorAddressesSnapshot?.Contains(address, StringComparer.Ordinal) == true) return true;
            }
            return false;
        }

        /// <summary>The validators that hold a share of any key of any vault a withdrawal request names: state, the same on every node.</summary>
        public static HashSet<string> WithdrawalKeyHolders(Transaction tx)
        {
            var holders = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (scUid, _) in VBTCService.GetVbtcV2WithdrawalOutflows(tx))
            {
                foreach (var key in VerifiedXCore.Bitcoin.Attestation.VaultKeyCheckReads.Rows(scUid)) // once per vault in a check
                    foreach (var holder in VerifiedXCore.Bitcoin.Attestation.BtcVaultKeys.Holders(key))
                        holders.Add(holder);
                if (VBTCService.IsKnownVault(scUid, VBTCService.RuleHeight)) continue; // those its code names hold its first key, above
                foreach (var holder in VBTCChainView.GetVault(scUid)?.Feature.ValidatorAddressesSnapshot ?? new List<string>())
                    if (!string.IsNullOrEmpty(holder)) holders.Add(holder);
            }
            return holders;
        }

        #endregion
    }
}
