using System.Collections.Concurrent;
using System.Numerics;
using Nethereum.RPC.Eth.DTOs;
using Nethereum.Web3;
using Nethereum.Web3.Accounts;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Bitcoin.Services
{
    /// <summary>One read of Base: the answer, or why there is none (<see cref="BaseRpc"/>).</summary>
    public readonly struct BaseAnswer<T>
    {
        private BaseAnswer(bool answered, T? value, string reason)
        {
            Answered = answered;
            Value = value;
            Reason = reason;
        }

        /// <summary>Whether a provider answered the read.</summary>
        public bool Answered { get; }
        public T? Value { get; }
        /// <summary>Why there is no answer: what the last provider asked said, or that none could be asked.</summary>
        public string Reason { get; }

        public static BaseAnswer<T> Yes(T value) => new(true, value, "");
        public static BaseAnswer<T> No(string reason) => new(false, default, reason ?? "");
    }

    /// <summary>A block of Base as a provider names it: its number and its hash.</summary>
    public readonly record struct BaseBlock(long Number, string Hash);

    /// <summary>What asking a provider for its chain id came to (<see cref="BaseRpc.CheckProvidersAtStartAsync"/>).</summary>
    public enum BaseProviderCheck
    {
        /// <summary>The provider serves this network's Base chain.</summary>
        OnBase,
        /// <summary>The provider serves another chain: it is set aside, and asked again later.</summary>
        OtherChain,
        /// <summary>The provider did not answer: it is asked again at the next read.</summary>
        NoAnswer,
    }

    /// <summary>
    /// A read of Base that failed because of the provider, not because of what was asked of it: the provider is not on
    /// this network's Base chain or did not say which chain it is on, or what it served is not Base's. Asking the same
    /// again of a provider that is right would answer; nothing about the block or the transaction asked for is learnt
    /// from it.
    /// </summary>
    public sealed class BaseProviderException : InvalidOperationException
    {
        public BaseProviderException(string message) : base(message) { }
    }

    /// <summary>
    /// Every read of Base and every transaction sent to it goes through here: this is the one place a client for a Base
    /// provider is made. A read is one of two kinds, and the caller says which by the method it calls.
    ///
    /// Authorizing: the answer decides something of value (a burn that pays an exit, the contract's signers and pending
    /// changes that a signature is given on, the code an upgrade is approved for).
    /// Advisory: the answer is shown, or sizes a request of this node's own (a balance, gas, a local record's status),
    /// and the contract or the chain judges what follows.
    ///
    /// An authorizing read takes only what is final on Base: a provider is asked for its finalized block (the newest
    /// block Base will not replace), contract state is read at that one block, and a transaction's receipt counts only
    /// from a block at or below it that is still on the provider's chain. What is newer is not refused, it is not
    /// answered yet (<see cref="BaseAnswer{T}.Answered"/> false): the caller asks again later. An advisory read is of
    /// the newest block.
    ///
    /// An authorizing read is not one provider's word: every configured provider is asked, and there is an answer only
    /// when <see cref="RequiredAgreement"/> of them, at different addresses, give the same one. That holds for "no" as
    /// for "yes". With fewer in agreement there is no answer yet. The burn watch takes a burn any provider serves as
    /// one to look into (so no single provider can hide a burn), and passes a range only once
    /// <see cref="RequiredAgreement"/> providers have read it; what it found is then held to the same agreement before
    /// anything is signed for it.
    ///
    /// A provider is asked only while it serves this network's Base chain (<see cref="Globals.BaseEvmChainId"/>, by its
    /// own eth_chainId). One that serves another chain is set aside for <see cref="SetAsideSeconds"/> and then asked
    /// again; none is set aside for good.
    /// </summary>
    public static class BaseRpc
    {
        /// <summary>The reason given when no provider is configured, or none was reached.</summary>
        public const string NoProviderReason = "no RPC reachable";

        /// <summary>Why a receipt is not taken yet: no provider has the transaction.</summary>
        public const string ReceiptNotFound = "receipt not found";

        /// <summary>Why a receipt is not taken yet: its block is newer than the provider's finalized block.</summary>
        public const string ReceiptNotFinal = "the transaction's block is not final on Base yet";

        /// <summary>Why a receipt is not taken: the block it names is not the one the provider's chain holds at that height.</summary>
        public const string ReceiptOffChain = "the transaction's block is not on Base's chain";

        /// <summary>Why a provider gives no authorizing answer: it names no finalized block.</summary>
        public const string NoFinalizedBlock = "the provider gave no finalized block";

        /// <summary>How many providers must give the same answer before an authorizing read has one.</summary>
        public const int RequiredAgreement = 2;

        /// <summary>Why an authorizing read has no answer yet although a provider gave one: too few gave the same.</summary>
        public const string NoAgreement = "fewer than 2 Base providers gave the same answer";

        /// <summary>Seconds a provider found on Base is used before its chain id is asked again.</summary>
        internal const int VerifiedForSeconds = 600;

        /// <summary>Seconds a provider found on another chain is left out before its chain id is asked again.</summary>
        internal const int SetAsideSeconds = 60;

        /// <summary>The clock the chain-id checks are timed by (seconds).</summary>
        internal static Func<long> Clock = () => TimeUtil.GetTime();

        private sealed record ChainCheck(long At, bool OnBase, string Found);

        private static readonly ConcurrentDictionary<string, ChainCheck> ChainChecks = new(StringComparer.Ordinal);

        /// <summary>
        /// The providers of Base mainnet a node asks where its configuration names none: three public endpoints run by
        /// three different parties, since what decides something of value needs <see cref="RequiredAgreement"/> providers
        /// that give the same answer. An operator's own providers, set in config.txt, take their place.
        /// </summary>
        public static readonly IReadOnlyList<string> MainnetDefaultProviders = new[]
        {
            "https://mainnet.base.org", "https://base-rpc.publicnode.com", "https://base.drpc.org",
        };

        /// <summary>The same for Base Sepolia, the testnets' Base chain.</summary>
        public static readonly IReadOnlyList<string> TestnetDefaultProviders = new[]
        {
            "https://sepolia.base.org", "https://base-sepolia-rpc.publicnode.com", "https://base-sepolia.drpc.org",
        };

        /// <summary>The default providers of this network's Base chain.</summary>
        public static IReadOnlyList<string> DefaultProviders => Globals.IsTestNet ? TestnetDefaultProviders : MainnetDefaultProviders;

        /// <summary>
        /// The three provider settings with the ones the configuration left out filled from <see cref="DefaultProviders"/>:
        /// each takes the next default whose address no setting holds yet. A setting the operator wrote is kept as it is.
        /// </summary>
        public static string[] WithDefaults(IReadOnlyList<string?> configured)
        {
            var filled = configured.Select(c => string.IsNullOrWhiteSpace(c) ? "" : c!.Trim()).ToArray();
            var held = new HashSet<string>(filled.Where(f => f.Length > 0).Select(AddressOf), StringComparer.OrdinalIgnoreCase);
            var spare = new Queue<string>(DefaultProviders.Where(d => !held.Contains(AddressOf(d))));
            for (var i = 0; i < filled.Length; i++)
                if (filled[i].Length == 0 && spare.Count > 0)
                    filled[i] = spare.Dequeue();
            return filled;
        }

        /// <summary>
        /// What the start check found when fewer than <see cref="RequiredAgreement"/> providers serve this network's
        /// Base chain; null when enough do, and before the check has run.
        /// </summary>
        public static string? StartWarning { get; private set; }

        /// <summary>The configured providers, in the order they are asked.</summary>
        public static IReadOnlyList<string> Providers() => BaseBridgeService.RpcUrlCandidates().ToList();

        /// <summary>
        /// The configured providers as they count toward agreement: one for each address (host and port). The same
        /// address written twice, or under two keys or paths, is one provider and cannot agree with itself.
        /// </summary>
        public static IReadOnlyList<string> DistinctProviders() =>
            Providers().GroupBy(AddressOf, StringComparer.OrdinalIgnoreCase).Select(g => g.First()).ToList();

        private static string AddressOf(string url)
        {
            try { return new Uri(url).Authority; }
            catch { return url; }
        }

        // ── The clients ──────────────────────────────────────────────────────────────────

        /// <summary>
        /// The longest one call to a provider is waited for. The node set none of its own, so every read of Base, and each
        /// loop that waits on one (the burn watch, the signer-set sync, a mint's checks), was bounded only by whatever the
        /// RPC library's default happened to be. It is the library's present default, now the node's own.
        /// </summary>
        internal static TimeSpan RpcTimeout = TimeSpan.FromSeconds(20);

        /// <summary>
        /// The longest answer read from a provider. What the node asks for is short: a block with its transactions'
        /// hashes, a receipt, a contract's code or state, and the bridge contract's own events over a range of blocks
        /// the burn watch narrows when a read fails. The RPC library set no limit, so a provider could answer any call
        /// with as much as it could send within <see cref="RpcTimeout"/>, and all of it was held and turned into
        /// objects. A longer answer now fails its call, as an answer that does not come does.
        /// </summary>
        internal static long MaxAnswerBytes = 4L * 1024 * 1024;

        /// <summary>
        /// The longest answer read when the burn watch has narrowed its read to one block: the bridge contract's events
        /// in one block are as long as the block's gas pays for, and the watch must read them to pass the block. This is
        /// room for a block of nothing else several times today's. The watch reads one block at a time only once the
        /// providers it needs could not read more, which one provider cannot bring about alone.
        /// </summary>
        internal static long MaxOneBlockAnswerBytes = 64L * 1024 * 1024;

        /// <summary>
        /// The longest one text (a name or a value) of an answer read as it arrives, in characters as sent. The longest
        /// text Base can put in such an answer is a log's data, in hex. A log pays 8 gas a byte of its data and, for the
        /// memory that data is built in, 3 gas a word and the square of the words over 512. A Base transaction is held to
        /// 2^24 gas (EIP-7825, since the Azul upgrade): one log carries at most about 1.52 million bytes, 3.05 million
        /// characters in hex. A deposit from Ethereum is not held to that cap but to the 20 million gas an Ethereum block
        /// lets a deposit buy: at most about 1.75 million bytes, 3.50 million characters. Both leave out the calldata the
        /// data must come from, so they are more than a log can carry. The other texts of a log, a receipt or a block are
        /// hashes, numbers and a 256-byte bloom. A longer text fails the call before it is gathered whole: the JSON
        /// reader held each text whole, at several times its length, and it is read no further. Should Base raise either
        /// limit, this rises with it.
        /// </summary>
        internal static int MaxAnswerTextChars = 4 * 1024 * 1024;

        /// <summary>
        /// The longest number or other token outside quotes in an answer read as it arrives. Base's answers give their
        /// numbers as hex texts; only the call's id and an error's code are sent bare. The JSON reader gathers such a
        /// token whole too, and makes a number too long for 64 bits with a parse whose time grows with the square of its
        /// length, so a longer one fails the call before it is gathered.
        /// </summary>
        internal const int MaxAnswerBareTokenChars = 256;

        /// <summary>The JSON-RPC client for one provider: its answers are buffered whole, up to <see cref="MaxAnswerBytes"/>.</summary>
        private static Nethereum.JsonRpc.Client.RpcClient Rpc(string url, long? maxAnswerBytes = null)
        {
            Nethereum.JsonRpc.Client.ClientBase.ConnectionTimeout = RpcTimeout;
            return new Nethereum.JsonRpc.Client.RpcClient(new Uri(url), VerifiedXCore.Utilities.NodeHttp.NewBaseProviderClient(maxAnswerBytes ?? MaxAnswerBytes));
        }

        private static Web3 Client(string url) => new Web3(Rpc(url));

        private static Web3 Client(Account account, string url) => new Web3(account, Rpc(url));

        // ── The chain id ─────────────────────────────────────────────────────────────────

        /// <summary>Whether a chain id (a burn event's own, or a provider's) is this network's Base chain.</summary>
        public static bool IsExpectedChain(BigInteger chainId) => chainId == new BigInteger(Globals.BaseEvmChainId);

        /// <summary>
        /// Whether a chain id written in the configuration is taken. The network decides which Base chain its bridge is
        /// on (<see cref="Globals.BaseEvmChainId"/>); any other id is refused and the network's is used.
        /// </summary>
        public static bool AcceptsConfiguredChainId(long configured)
        {
            if (configured == Globals.BaseEvmChainId) return true;
            ErrorLogUtility.LogError(
                $"[BaseBridge] BaseBridgeChainId={configured} is refused: this network's bridge is on Base chain {Globals.BaseEvmChainId}, and that id is used.",
                "BaseRpc.AcceptsConfiguredChainId");
            return false;
        }

        /// <summary>The provider as it is named in a log: its host, never its path or query (a key may be in them).</summary>
        internal static string NameOf(string url)
        {
            try { return new Uri(url).Host; }
            catch { return "(unreadable address)"; }
        }

        private static string CheckKey(string url) => Globals.BaseEvmChainId + "|" + url;

        /// <summary>
        /// Whether <paramref name="url"/> serves this network's Base chain, by its own eth_chainId. The answer is kept:
        /// <see cref="VerifiedForSeconds"/> for a provider on Base, <see cref="SetAsideSeconds"/> for one on another
        /// chain. A provider that does not answer is not judged, and is asked again at the next read.
        /// </summary>
        internal static async Task<(BaseProviderCheck Check, string Reason)> CheckChainAsync(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return (BaseProviderCheck.NoAnswer, NoProviderReason);
            var key = CheckKey(url);
            var now = Clock();
            if (ChainChecks.TryGetValue(key, out var kept) && now - kept.At < (kept.OnBase ? VerifiedForSeconds : SetAsideSeconds))
                return kept.OnBase ? (BaseProviderCheck.OnBase, "") : (BaseProviderCheck.OtherChain, OtherChainReason(kept.Found));

            BigInteger found;
            try { found = (await Client(url).Eth.ChainId.SendRequestAsync()).Value; }
            catch (Exception ex) { return (BaseProviderCheck.NoAnswer, $"the provider did not give its chain id: {ex.Message}"); }

            var onBase = IsExpectedChain(found);
            var was = ChainChecks.TryGetValue(key, out var before) ? before : null;
            ChainChecks[key] = new ChainCheck(now, onBase, found.ToString());
            if (!onBase && was is not { OnBase: false })
                ErrorLogUtility.LogError(
                    $"[BaseBridge] Provider {NameOf(url)} serves chain {found}, not Base chain {Globals.BaseEvmChainId}. It is not asked; its chain id is checked again every {SetAsideSeconds} s.",
                    "BaseRpc.CheckChainAsync");
            else if (onBase && was is { OnBase: false })
                LogUtility.Log($"[BaseBridge] Provider {NameOf(url)} serves Base chain {Globals.BaseEvmChainId} again and is asked again.", "BaseRpc.CheckChainAsync");
            return onBase ? (BaseProviderCheck.OnBase, "") : (BaseProviderCheck.OtherChain, OtherChainReason(found.ToString()));
        }

        private static string OtherChainReason(string found) =>
            $"the provider serves chain {found}, not Base chain {Globals.BaseEvmChainId}";

        /// <summary>
        /// Asks every configured provider for its chain id when the node starts, and logs each: one on another chain is
        /// set aside from the first read on, not only once a read meets it.
        /// </summary>
        public static async Task<IReadOnlyList<(string Url, BaseProviderCheck Check)>> CheckProvidersAtStartAsync()
        {
            var results = new List<(string Url, BaseProviderCheck Check)>();
            foreach (var url in Providers())
            {
                var (check, reason) = await CheckChainAsync(url);
                results.Add((url, check));
                if (check == BaseProviderCheck.OnBase)
                    LogUtility.Log($"[BaseBridge] Provider {NameOf(url)} serves Base chain {Globals.BaseEvmChainId}.", "BaseRpc.CheckProvidersAtStartAsync");
                else if (check == BaseProviderCheck.NoAnswer)
                    LogUtility.Log($"[BaseBridge] Provider {NameOf(url)} was not reached at start ({reason}); it is asked again when Base is next read.", "BaseRpc.CheckProvidersAtStartAsync");
            }
            // What decides something of value needs RequiredAgreement providers, at different addresses, that give the
            // same answer. With fewer usable the node reads nothing of that kind, and its operator is told at once.
            var usable = results.Where(r => r.Check == BaseProviderCheck.OnBase).Select(r => AddressOf(r.Url)).Distinct(StringComparer.OrdinalIgnoreCase).Count();
            StartWarning = usable >= RequiredAgreement ? null
                : $"[BaseBridge] Only {usable} of the {results.Count} configured Base providers can be read from, and {RequiredAgreement} that agree are needed. "
                  + "Until then this node gives no vote on bridge exits, admits none, and signs nothing that rests on the Base contract. "
                  + "Set BaseBridgeRpcUrl, BaseBridgeRpcUrl2 and BaseBridgeRpcUrl3 in config.txt to three providers of Base run by different parties.";
            if (StartWarning != null)
            {
                ErrorLogUtility.LogError(StartWarning, "BaseRpc.CheckProvidersAtStartAsync");
                Console.WriteLine(StartWarning);
            }
            return results;
        }

        /// <summary>Test seam: forget every provider's chain-id check.</summary>
        internal static void ForgetChainChecksForTests()
        {
            ChainChecks.Clear();
            BaseBridgeService.ForgetBurnReads(); // the providers stood in for have changed: nothing read from them is kept
        }

        // ── Authorizing reads ────────────────────────────────────────────────────────────

        /// <summary>
        /// An authorizing read of contract state. Every provider is asked at once; <paramref name="read"/> is given the
        /// provider's client and the block to read at (the provider's finalized block, one block for every call of the
        /// read). The answer is the one <see cref="RequiredAgreement"/> providers give alike, <paramref name="same"/>
        /// naming what makes two answers the same; until then there is none. A provider that throws, or names no
        /// finalized block, has no answer.
        /// </summary>
        public static Task<BaseAnswer<T>> AuthorizingAgreedAsync<T>(Func<Web3, BlockParameter, Task<T>> read, Func<T, string> same) =>
            AgreedAsync<T>(async (web3, block) =>
            {
                var value = await read(web3, At(block));
                return BaseAnswer<(T Value, string Key)>.Yes((value, same(value)));
            });

        /// <summary>
        /// An authorizing read of a transaction's receipt. Every provider is asked at once. A provider's receipt is handed
        /// to <paramref name="judge"/> only from a block at or below that provider's finalized block whose hash is the
        /// one its chain holds at that height; <paramref name="judge"/> says what the receipt answers. The answer is the
        /// one <see cref="RequiredAgreement"/> providers give alike, from a receipt in the same block
        /// (<paramref name="same"/> names what makes two answers the same): "it is not the burn" needs that agreement as
        /// much as "it is". Until then there is no answer, for <see cref="NoAgreement"/> or, when no provider had a
        /// receipt to judge, the reason one gave (<see cref="ReceiptNotFound"/>, <see cref="ReceiptNotFinal"/>,
        /// <see cref="ReceiptOffChain"/>).
        /// </summary>
        public static Task<BaseAnswer<T>> AuthorizingReceiptAsync<T>(string txHash, Func<TransactionReceipt, BaseAnswer<T>> judge, Func<T, string> same) =>
            AgreedAsync<T>(async (web3, final) =>
            {
                var receipt = await web3.Eth.Transactions.GetTransactionReceipt.SendRequestAsync(txHash);
                if (receipt == null) return BaseAnswer<(T Value, string Key)>.No(ReceiptNotFound);
                if (receipt.BlockNumber == null || receipt.BlockNumber.Value > final.Number) return BaseAnswer<(T Value, string Key)>.No(ReceiptNotFinal);
                var held = await web3.Eth.Blocks.GetBlockWithTransactionsHashesByNumber.SendRequestAsync(new BlockParameter(receipt.BlockNumber));
                if (held == null || string.IsNullOrEmpty(held.BlockHash) || !string.Equals(held.BlockHash, receipt.BlockHash, StringComparison.OrdinalIgnoreCase))
                    return BaseAnswer<(T Value, string Key)>.No(ReceiptOffChain);
                var judged = judge(receipt);
                return judged.Answered
                    ? BaseAnswer<(T Value, string Key)>.Yes((judged.Value!, receipt.BlockHash.ToLowerInvariant() + "|" + same(judged.Value!)))
                    : BaseAnswer<(T Value, string Key)>.No(judged.Reason);
            });

        /// <summary>
        /// An authorizing read by a caller that reads one named provider itself (through <see cref="AuthorizingAtAsync"/>):
        /// every one of <paramref name="providers"/> is asked at once with <paramref name="read"/>, and the answer is the
        /// one <see cref="RequiredAgreement"/> of them give alike. A provider whose read throws gives none.
        /// </summary>
        public static Task<BaseAnswer<T>> AgreedAmongAsync<T>(IEnumerable<string> providers, Func<string, Task<T>> read, Func<T, string> same) =>
            AgreeAsync(providers.Select(async provider =>
            {
                try
                {
                    var value = await read(provider);
                    return BaseAnswer<(T Value, string Key)>.Yes((value, same(value)));
                }
                catch (Exception ex) { return BaseAnswer<(T Value, string Key)>.No(ex.Message); }
            }));

        /// <summary>
        /// An authorizing read of the newest block, asked of the providers in their configured order until one answers.
        /// Only for a rule that was written for the newest block and one provider and is also judged in a block: its
        /// answers stay as they were. Every other authorizing read takes what is final and agreed.
        /// </summary>
        public static Task<BaseAnswer<T>> AuthorizingNewestAskAsync<T>(Func<Web3, Task<BaseAnswer<T>>> ask) =>
            FirstAsync(ask);

        /// <summary>What one provider made of a read the burn watch asked several providers for.</summary>
        /// <param name="Provider">The provider, as configured.</param>
        /// <param name="Read">Whether it answered the read.</param>
        /// <param name="ProviderAtFault">
        /// When it did not: whether that was the provider's fault (it is not on Base, or what it served is not Base's)
        /// rather than a failure of the read itself.
        /// </param>
        public sealed record BaseProviderRead<T>(string Provider, bool Read, T? Value, bool ProviderAtFault, string Reason);

        /// <summary>
        /// The providers the burn watch can read from now, each with its finalized block: on Base, and naming one. The
        /// watch reads to the newest block that <see cref="RequiredAgreement"/> of them hold final.
        /// </summary>
        public static async Task<IReadOnlyList<(string Provider, BaseBlock Final)>> AuthorizingWatchProvidersAsync()
        {
            var asked = await Task.WhenAll(DistinctProviders().Select(async url =>
            {
                try
                {
                    var (check, _) = await CheckChainAsync(url);
                    if (check != BaseProviderCheck.OnBase) return (Provider: url, Final: (BaseBlock?)null);
                    return (Provider: url, Final: await FinalizedAsync(Client(url)));
                }
                catch { return (Provider: url, Final: (BaseBlock?)null); }
            }));
            return asked.Where(a => a.Final != null).Select(a => (a.Provider, a.Final!.Value)).ToList();
        }

        /// <summary>
        /// A read of blocks the caller names (the burn watch's ranges, no newer than the providers' finalized blocks),
        /// asked of each of <paramref name="providers"/> for itself, at once. Nothing is thrown: each provider's
        /// answer, or why it has none, is returned.
        /// </summary>
        /// <param name="maxAnswerBytes">The longest answer read for this read's calls, where it is not <see cref="MaxAnswerBytes"/>.</param>
        public static async Task<IReadOnlyList<BaseProviderRead<T>>> AuthorizingEachAsync<T>(IEnumerable<string> providers, Func<Web3, Task<T>> read, long? maxAnswerBytes = null) =>
            await Task.WhenAll(providers.Select(async url =>
            {
                try
                {
                    var (check, reason) = await CheckChainAsync(url);
                    if (check != BaseProviderCheck.OnBase) return new BaseProviderRead<T>(url, false, default, true, reason);
                    return new BaseProviderRead<T>(url, true, await read(maxAnswerBytes == null ? Client(url) : new Web3(Rpc(url, maxAnswerBytes))), false, "");
                }
                catch (BaseProviderException ex) { return new BaseProviderRead<T>(url, false, default, true, ex.Message); }
                catch (Exception ex) { return new BaseProviderRead<T>(url, false, default, false, ex.Message); }
            }));

        /// <summary>
        /// <see cref="AuthorizingEachAsync{T}(IEnumerable{string}, Func{Web3, Task{T}}, long?)"/>, with each provider's URL
        /// given to <paramref name="read"/> beside its client (whose answers are held to <see cref="MaxAnswerBytes"/>), for a
        /// read that also makes calls of its own to the provider (<see cref="StreamedLogsAsync"/>).
        /// </summary>
        public static async Task<IReadOnlyList<BaseProviderRead<T>>> AuthorizingEachAsync<T>(IEnumerable<string> providers, Func<string, Web3, Task<T>> read) =>
            await Task.WhenAll(providers.Select(async url =>
            {
                try
                {
                    var (check, reason) = await CheckChainAsync(url);
                    if (check != BaseProviderCheck.OnBase) return new BaseProviderRead<T>(url, false, default, true, reason);
                    return new BaseProviderRead<T>(url, true, await read(url, Client(url)), false, "");
                }
                catch (BaseProviderException ex) { return new BaseProviderRead<T>(url, false, default, true, ex.Message); }
                catch (Exception ex) { return new BaseProviderRead<T>(url, false, default, false, ex.Message); }
            }));

        /// <summary>
        /// The logs eth_getLogs answers for <paramref name="filter"/>, each handed to <paramref name="each"/> as it is read
        /// from the provider and only what that returns kept (null: nothing), up to <paramref name="maxAnswerBytes"/> (a
        /// longer answer fails the call) and within <see cref="RpcTimeout"/> (and <paramref name="until"/>, when given).
        /// The RPC library holds a whole answer, parses it into a tree of tokens and only then makes the logs, so one
        /// provider's answer of the longest a one-block read takes held over a gigabyte on every node that asked it. Read
        /// this way a log's text is held only until <paramref name="each"/> has taken what it needs from it.
        /// </summary>
        public static async Task<List<T>> StreamedLogsAsync<T>(string url, NewFilterInput filter, long maxAnswerBytes, Func<FilterLog, T?> each, CancellationToken until = default) where T : class =>
            (await StreamedCallAsync(url, "eth_getLogs", new Newtonsoft.Json.Linq.JArray(Newtonsoft.Json.Linq.JObject.FromObject(filter, Serializer)), maxAnswerBytes,
                (reader, cancel) => LogsOfAsync(reader, each, cancel), until)).Value;

        /// <summary>The logs eth_getLogs answers for <paramref name="filter"/>, as <see cref="StreamedLogsAsync{T}"/> reads them, each kept whole.</summary>
        public static async Task<FilterLog[]> StreamedLogsAsync(string url, NewFilterInput filter, long maxAnswerBytes) =>
            (await StreamedLogsAsync(url, filter, maxAnswerBytes, log => log)).ToArray();

        /// <summary>
        /// The logs of a transaction's receipt, read as <see cref="StreamedLogsAsync{T}"/> reads logs, with the length of the
        /// answer. A receipt is an object with its list of logs: one without that list, or none at all, is refused, as is
        /// an answer that ends before it is whole. The receipt's other fields are passed over unread.
        /// </summary>
        public static async Task<(List<T> Logs, long Bytes)> StreamedReceiptLogsAsync<T>(string url, string txHash, long maxAnswerBytes, Func<FilterLog, T?> each, CancellationToken until = default) where T : class =>
            await StreamedCallAsync(url, "eth_getTransactionReceipt", new Newtonsoft.Json.Linq.JArray(txHash), maxAnswerBytes, async (reader, cancel) =>
            {
                if (reader.TokenType == Newtonsoft.Json.JsonToken.Null) throw new BaseProviderException($"the provider holds no receipt of {txHash}");
                List<T>? logs = null;
                await FieldsOfAsync(reader, async name =>
                {
                    if (name == "logs") logs = await LogsOfAsync(reader, each, cancel).ConfigureAwait(false);
                    else await reader.SkipAsync(cancel).ConfigureAwait(false);
                }, "receipt", cancel).ConfigureAwait(false);
                return logs ?? throw new FormatException("The provider's receipt has no list of logs.");
            }, until);

        /// <summary>
        /// The hashes of the transactions in Base block <paramref name="block"/>, read as <see cref="StreamedLogsAsync{T}"/>
        /// reads an answer (its other fields passed over unread), with the block's hash. Throws when the provider does not
        /// hold the block, or names its transactions other than as a list of texts.
        /// </summary>
        public static async Task<(List<string> Transactions, string Hash)> StreamedBlockTransactionsAsync(string url, long block, long maxAnswerBytes, CancellationToken until = default) =>
            (await StreamedCallAsync(url, "eth_getBlockByNumber", new Newtonsoft.Json.Linq.JArray("0x" + block.ToString("x"), false), maxAnswerBytes, async (reader, cancel) =>
            {
                if (reader.TokenType == Newtonsoft.Json.JsonToken.Null) throw new BaseProviderException($"the provider does not hold Base block {block}");
                List<string>? transactions = null;
                var hash = "";
                await FieldsOfAsync(reader, async name =>
                {
                    if (name == "hash" && reader.TokenType == Newtonsoft.Json.JsonToken.String) hash = (string)reader.Value!;
                    else if (name == "transactions")
                    {
                        if (reader.TokenType != Newtonsoft.Json.JsonToken.StartArray) throw new FormatException("The provider's block lists its transactions other than as a list.");
                        transactions = new List<string>();
                        while (true)
                        {
                            await NextAsync(reader, cancel).ConfigureAwait(false);
                            if (reader.TokenType == Newtonsoft.Json.JsonToken.EndArray) break;
                            transactions.Add(reader.TokenType == Newtonsoft.Json.JsonToken.String ? (string)reader.Value! : throw new FormatException("The provider's block names a transaction other than by its hash."));
                        }
                    }
                    else await reader.SkipAsync(cancel).ConfigureAwait(false);
                }, "block", cancel).ConfigureAwait(false);
                if (transactions == null || hash.Length == 0) throw new FormatException("The provider's block has no hash or no list of transactions.");
                return (transactions, hash);
            }, until)).Value;

        /// <summary>
        /// One JSON-RPC call whose answer is read as it arrives, up to <paramref name="maxAnswerBytes"/> and within
        /// <see cref="RpcTimeout"/> and <paramref name="until"/> (its body as well as its headers: a provider that sends a
        /// byte now and then does not hold the read), its result read token by token by <paramref name="readResult"/>; the
        /// length read with it. The answer is read to its end and must be whole: one that ends early, holds no result, or
        /// holds an error is refused (nothing of an error but its code and message is kept).
        /// </summary>
        private static async Task<(TResult Value, long Bytes)> StreamedCallAsync<TResult>(string url, string method, Newtonsoft.Json.Linq.JArray parameters, long maxAnswerBytes,
            Func<Newtonsoft.Json.JsonTextReader, CancellationToken, Task<TResult>> readResult, CancellationToken until)
        {
            var request = new Newtonsoft.Json.Linq.JObject { ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = method, ["params"] = parameters };
            var uri = new Uri(url);
            using var client = VerifiedXCore.Utilities.NodeHttp.NewBaseProviderClient(maxAnswerBytes);
            using var content = new StringContent(request.ToString(Newtonsoft.Json.Formatting.None), System.Text.Encoding.UTF8, "application/json");
            using var post = new HttpRequestMessage(HttpMethod.Post, uri) { Content = content };
            if (!string.IsNullOrEmpty(uri.UserInfo)) // credentials in the provider's URL, as the RPC library sends them
                post.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Basic",
                    Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(Uri.UnescapeDataString(uri.UserInfo))));
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(until);
            deadline.CancelAfter(RpcTimeout);
            var cancel = deadline.Token;
            using var response = await client.SendAsync(post, HttpCompletionOption.ResponseHeadersRead, cancel).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is { } announced && announced > maxAnswerBytes)
                throw new HttpRequestException($"The provider's answer is {announced} bytes, more than the {maxAnswerBytes} read.");
            // The JSON reader hands its own reads no token, so the stream ends each read at the deadline itself.
            using var stream = new HeldTo(await response.Content.ReadAsStreamAsync(cancel).ConfigureAwait(false), maxAnswerBytes, cancel);
            using var text = new ShortTexts(new StreamReader(stream, System.Text.Encoding.UTF8), MaxAnswerTextChars);
            using var reader = new Newtonsoft.Json.JsonTextReader(text)
            {
                MaxDepth = 64, DateParseHandling = Newtonsoft.Json.DateParseHandling.None, FloatParseHandling = Newtonsoft.Json.FloatParseHandling.Decimal,
            };
            await NextAsync(reader, cancel).ConfigureAwait(false);
            var read = false;
            TResult value = default!;
            Exception? error = null;
            await FieldsOfAsync(reader, async name =>
            {
                if (name == "result" && !read) { value = await readResult(reader, cancel).ConfigureAwait(false); read = true; }
                else if (name == "error") error ??= await ErrorOfAsync(reader, cancel).ConfigureAwait(false);
                else await reader.SkipAsync(cancel).ConfigureAwait(false);
            }, "JSON-RPC answer", cancel).ConfigureAwait(false);
            if (await reader.ReadAsync(cancel).ConfigureAwait(false)) throw new FormatException("The provider's answer goes on past its end.");
            if (error != null) throw error;
            if (!read) throw new FormatException("The provider's answer holds no result.");
            return (value, stream.Position);
        }

        /// <summary>The next token of the answer; an answer that ends here is cut off, and refused.</summary>
        private static async Task NextAsync(Newtonsoft.Json.JsonTextReader reader, CancellationToken cancel)
        {
            if (!await reader.ReadAsync(cancel).ConfigureAwait(false)) throw new FormatException("The provider's answer ends before it is whole.");
        }

        /// <summary>
        /// The fields of the object the reader is at, each handed by name to <paramref name="field"/> with the reader at
        /// its value (which <paramref name="field"/> reads or passes over), to the object's end.
        /// </summary>
        private static async Task FieldsOfAsync(Newtonsoft.Json.JsonTextReader reader, Func<string, Task> field, string what, CancellationToken cancel)
        {
            if (reader.TokenType != Newtonsoft.Json.JsonToken.StartObject) throw new FormatException($"The provider's {what} is not an object.");
            while (true)
            {
                await NextAsync(reader, cancel).ConfigureAwait(false);
                if (reader.TokenType == Newtonsoft.Json.JsonToken.EndObject) return;
                if (reader.TokenType != Newtonsoft.Json.JsonToken.PropertyName) throw new FormatException($"The provider's {what} is not an object.");
                var name = (string)reader.Value!;
                await NextAsync(reader, cancel).ConfigureAwait(false);
                await field(name).ConfigureAwait(false);
            }
        }

        /// <summary>A JSON-RPC error answer's code and message (the message cut short), its other members passed over unread.</summary>
        private static async Task<Exception> ErrorOfAsync(Newtonsoft.Json.JsonTextReader reader, CancellationToken cancel)
        {
            var code = 0;
            var message = "";
            if (reader.TokenType != Newtonsoft.Json.JsonToken.StartObject)
            {
                await reader.SkipAsync(cancel).ConfigureAwait(false);
                return new Nethereum.JsonRpc.Client.RpcResponseException(new Nethereum.JsonRpc.Client.RpcError(code, message));
            }
            await FieldsOfAsync(reader, async name =>
            {
                if (name == "code" && reader.TokenType == Newtonsoft.Json.JsonToken.Integer && reader.Value is long c && c >= int.MinValue && c <= int.MaxValue) code = (int)c;
                else if (name == "message" && reader.TokenType == Newtonsoft.Json.JsonToken.String) { var m = (string)reader.Value!; message = m.Length > 512 ? m[..512] : m; }
                else await reader.SkipAsync(cancel).ConfigureAwait(false);
            }, "error", cancel).ConfigureAwait(false);
            return new Nethereum.JsonRpc.Client.RpcResponseException(new Nethereum.JsonRpc.Client.RpcError(code, message));
        }

        /// <summary>A list of logs (null as none), each read by <see cref="LogOfAsync"/> and handed to <paramref name="each"/>.</summary>
        private static async Task<List<T>> LogsOfAsync<T>(Newtonsoft.Json.JsonTextReader reader, Func<FilterLog, T?> each, CancellationToken cancel) where T : class
        {
            var kept = new List<T>();
            if (reader.TokenType == Newtonsoft.Json.JsonToken.Null) return kept;
            if (reader.TokenType != Newtonsoft.Json.JsonToken.StartArray) throw new FormatException("The provider's logs are not a list.");
            while (true)
            {
                await NextAsync(reader, cancel).ConfigureAwait(false);
                if (reader.TokenType == Newtonsoft.Json.JsonToken.EndArray) return kept;
                if (each(await LogOfAsync(reader, cancel).ConfigureAwait(false)) is { } item) kept.Add(item);
            }
        }

        private static readonly Newtonsoft.Json.JsonSerializer Serializer =
            Newtonsoft.Json.JsonSerializer.Create(Nethereum.JsonRpc.Client.DefaultJsonSerializerSettingsFactory.BuildDefaultJsonSerializerSettings());

        private static readonly HashSet<string> TextFieldsOfALog = new(StringComparer.Ordinal)
            { "address", "blockHash", "blockNumber", "data", "logIndex", "transactionHash", "transactionIndex", "type" };

        /// <summary>
        /// One log of an answer, read field by field: each field a log has is a text (its topics a list of texts, "removed"
        /// a boolean); one of those sent as anything else is no log, and the answer is refused rather than read into a
        /// tree. Fields a log does not have are passed over unread.
        /// </summary>
        private static async Task<FilterLog> LogOfAsync(Newtonsoft.Json.JsonTextReader reader, CancellationToken cancel)
        {
            var log = new FilterLog();
            await FieldsOfAsync(reader, async name =>
            {
                if (name == "topics")
                {
                    if (reader.TokenType == Newtonsoft.Json.JsonToken.Null) return;
                    if (reader.TokenType != Newtonsoft.Json.JsonToken.StartArray) throw new FormatException("The provider served a log whose topics are not a list.");
                    var topics = new List<object>();
                    while (true)
                    {
                        await NextAsync(reader, cancel).ConfigureAwait(false);
                        if (reader.TokenType == Newtonsoft.Json.JsonToken.EndArray) break;
                        topics.Add(reader.TokenType == Newtonsoft.Json.JsonToken.String ? (string)reader.Value! : throw new FormatException("The provider served a topic that is not a text."));
                    }
                    log.Topics = topics.ToArray();
                    return;
                }
                if (name == "removed")
                {
                    if (reader.TokenType == Newtonsoft.Json.JsonToken.Boolean) log.Removed = (bool)reader.Value!;
                    else await reader.SkipAsync(cancel).ConfigureAwait(false);
                    return;
                }
                if (!TextFieldsOfALog.Contains(name)) { await reader.SkipAsync(cancel).ConfigureAwait(false); return; }
                if (reader.TokenType == Newtonsoft.Json.JsonToken.Null) return;
                if (reader.TokenType != Newtonsoft.Json.JsonToken.String) throw new FormatException($"The provider served a log whose {name} is not a text.");
                var value = (string)reader.Value!;
                switch (name)
                {
                    case "address": log.Address = value; break;
                    case "blockHash": log.BlockHash = value; break;
                    case "blockNumber": log.BlockNumber = new Nethereum.Hex.HexTypes.HexBigInteger(value); break;
                    case "data": log.Data = value; break;
                    case "logIndex": log.LogIndex = new Nethereum.Hex.HexTypes.HexBigInteger(value); break;
                    case "transactionHash": log.TransactionHash = value; break;
                    case "transactionIndex": log.TransactionIndex = new Nethereum.Hex.HexTypes.HexBigInteger(value); break;
                    case "type": log.Type = value; break;
                }
            }, "log", cancel).ConfigureAwait(false);
            return log;
        }

        /// <summary>
        /// A stream read no further than a limit (a read past it fails, as an answer longer than a client takes does) and
        /// no later than a deadline: every read of the answer is given <c>deadline</c> whatever token it is asked with
        /// (the readers above it pass none), so one waiting on a provider that has stopped sending ends when it passes and
        /// the connection is closed.
        /// </summary>
        private sealed class HeldTo : Stream
        {
            private readonly Stream _inner;
            private readonly long _limit;
            private readonly CancellationToken _deadline;
            private long _read;
            public HeldTo(Stream inner, long limit, CancellationToken deadline) { _inner = inner; _limit = limit; _deadline = deadline; }
            private int Count(int n)
            {
                _read += n;
                if (_read > _limit) throw new HttpRequestException($"The provider's answer is longer than the {_limit} bytes read.");
                return n;
            }
            private async ValueTask<int> ReadByAsync(Memory<byte> buffer, CancellationToken token)
            {
                if (!token.CanBeCanceled || token == _deadline) return Count(await _inner.ReadAsync(buffer, _deadline).ConfigureAwait(false));
                using var both = CancellationTokenSource.CreateLinkedTokenSource(token, _deadline);
                return Count(await _inner.ReadAsync(buffer, both.Token).ConfigureAwait(false));
            }
            public override int Read(byte[] buffer, int offset, int count) => ReadByAsync(buffer.AsMemory(offset, count), default).AsTask().GetAwaiter().GetResult();
            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token) => ReadByAsync(buffer.AsMemory(offset, count), token).AsTask();
            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default) => ReadByAsync(buffer, token);
            protected override void Dispose(bool disposing) { if (disposing) _inner.Dispose(); base.Dispose(disposing); }
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => _read; set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }

        /// <summary>
        /// The JSON text of an answer, passed on as it is read, with every text in it (between double quotes, escapes
        /// counted as sent) no longer than <c>limit</c> characters, every token outside them (a number, true, false, null)
        /// no longer than <see cref="MaxAnswerBareTokenChars"/>, and nothing outside them that JSON does not allow there:
        /// the JSON reader also takes texts in single quotes, comments and other tokens JSON does not have, and gathers
        /// each whole. A read that would pass on more of one fails, so the JSON reader, which gathers a token whole before
        /// handing it on, never holds more of it than that.
        /// </summary>
        private sealed class ShortTexts : TextReader
        {
            private readonly TextReader _inner;
            private readonly int _limit;
            private bool _inText;
            private bool _escaped;
            private int _length;
            public ShortTexts(TextReader inner, int limit) { _inner = inner; _limit = limit; }

            private int Check(ReadOnlySpan<char> read)
            {
                foreach (var c in read)
                {
                    if (!_inText)
                    {
                        if (c == '"') { _inText = true; _length = 0; }
                        else if (c is '{' or '}' or '[' or ']' or ':' or ',' or ' ' or '\t' or '\n' or '\r') _length = 0;
                        else if (!IsBare(c)) throw new FormatException("The provider's answer holds what JSON does not have outside a text.");
                        else if (++_length > MaxAnswerBareTokenChars)
                            throw new HttpRequestException($"The provider's answer holds a token longer than the {MaxAnswerBareTokenChars} characters read.");
                        continue;
                    }
                    if (_escaped) _escaped = false;
                    else if (c == '\\') _escaped = true;
                    else if (c == '"') { _inText = false; _length = 0; continue; }
                    if (++_length > _limit) throw new HttpRequestException($"The provider's answer holds a text longer than the {_limit} characters read.");
                }
                return read.Length;
            }

            /// <summary>Whether <paramref name="c"/> may be part of a JSON number, true, false or null.</summary>
            private static bool IsBare(char c) =>
                c is (>= '0' and <= '9') or '-' or '+' or '.' or 'e' or 'E' or 't' or 'r' or 'u' or 'f' or 'a' or 'l' or 's' or 'n';

            public override int Read(char[] buffer, int index, int count) => Check(buffer.AsSpan(index, _inner.Read(buffer, index, count)));
            public override int Read(Span<char> buffer) => Check(buffer[.._inner.Read(buffer)]);
            public override async Task<int> ReadAsync(char[] buffer, int index, int count)
            {
                var n = await _inner.ReadAsync(buffer, index, count).ConfigureAwait(false);
                return Check(buffer.AsSpan(index, n));
            }
            public override async ValueTask<int> ReadAsync(Memory<char> buffer, CancellationToken token = default)
            {
                var n = await _inner.ReadAsync(buffer, token).ConfigureAwait(false);
                return Check(buffer.Span[..n]);
            }
            public override int Read()
            {
                var c = _inner.Read();
                if (c >= 0) Check(stackalloc char[] { (char)c });
                return c;
            }
            public override int Peek() => _inner.Peek();
            protected override void Dispose(bool disposing) { if (disposing) _inner.Dispose(); base.Dispose(disposing); }
        }

        /// <summary>
        /// An authorizing read of contract state asked of one provider the caller names (a caller that walks the
        /// providers itself). <paramref name="read"/> is given the block to read at: that provider's finalized block,
        /// one block for every call of the read. Throws when the provider is not on Base or names no finalized block,
        /// or when the read does.
        /// </summary>
        public static async Task<T> AuthorizingAtAsync<T>(string url, Func<Web3, BlockParameter, Task<T>> read)
        {
            var (check, reason) = await CheckChainAsync(url);
            if (check != BaseProviderCheck.OnBase) throw new BaseProviderException($"Base cannot be read: {reason}");
            var web3 = Client(url);
            var final = await FinalizedAsync(web3) ?? throw new BaseProviderException($"Base cannot be read: {NoFinalizedBlock}");
            return await read(web3, At(final));
        }

        // ── Advisory reads ───────────────────────────────────────────────────────────────

        /// <summary>An advisory read, asked of the providers in their configured order until one does not throw.</summary>
        public static Task<BaseAnswer<T>> AdvisoryFirstAsync<T>(Func<Web3, Task<T>> read) =>
            FirstAsync<T>(async web3 => BaseAnswer<T>.Yes(await read(web3)));

        /// <summary>
        /// An advisory yes or no that keeps this node from acting (a lock already minted, a burn already refunded): asked of
        /// every provider on Base at once, yes only when every one that answers says yes, no as soon as one says no. Taken
        /// from the first provider that answered, one provider saying yes stopped every mint or refund through this node; an
        /// honest no now overrules it, and a false no only sends what the contract refuses. No answer when none answered.
        /// </summary>
        public static async Task<BaseAnswer<bool>> AdvisoryEveryYesAsync(Func<Web3, Task<bool>> read)
        {
            var pending = DistinctProviders().Select(async url =>
            {
                try
                {
                    var (check, reason) = await CheckChainAsync(url);
                    if (check != BaseProviderCheck.OnBase) return BaseAnswer<bool>.No(reason);
                    return BaseAnswer<bool>.Yes(await read(Client(url)));
                }
                catch (Exception ex) { return BaseAnswer<bool>.No(ex.Message); }
            }).ToList();
            // A no settles it: answered as soon as one comes, without waiting on a provider that is slow to answer.
            var yes = 0;
            string? reasonGiven = null;
            while (pending.Count > 0)
            {
                var done = await Task.WhenAny(pending);
                pending.Remove(done);
                var answer = await done;
                if (answer.Answered && !answer.Value) return BaseAnswer<bool>.Yes(false);
                if (answer.Answered) yes++;
                else reasonGiven ??= string.IsNullOrEmpty(answer.Reason) ? null : answer.Reason;
            }
            return yes > 0 ? BaseAnswer<bool>.Yes(true) : BaseAnswer<bool>.No(reasonGiven ?? NoProviderReason);
        }

        /// <summary>
        /// An advisory yes, no or not yet that marks an action of this node done (a mint it sent went into a block and
        /// succeeded): asked of every provider on Base at once. Yes only when every provider that answers has an answer and
        /// says yes; no as soon as one says no; not yet (null) when one that answers has none yet, or when none answers. Taken
        /// from the first provider with an answer, one provider's wrong yes marked a mint that reverted as done, and the
        /// holder's retry was refused. Not yet leaves the action to be asked again, and the contract's own record decides it.
        /// </summary>
        public static async Task<bool?> AdvisoryEveryProviderAgreesAsync(Func<Web3, Task<bool?>> read)
        {
            var pending = DistinctProviders().Select(async url =>
            {
                try
                {
                    if ((await CheckChainAsync(url)).Item1 != BaseProviderCheck.OnBase) return (Answered: false, Value: (bool?)null);
                    return (Answered: true, Value: await read(Client(url)));
                }
                catch (Exception) { return (Answered: false, Value: (bool?)null); }
            }).ToList();
            var yes = 0;
            var notYet = false;
            while (pending.Count > 0)
            {
                var done = await Task.WhenAny(pending);
                pending.Remove(done);
                var (answered, value) = await done;
                if (!answered) continue;
                if (value == false) return false;                                // a no settles it
                if (value == true) yes++;
                else notYet = true;
            }
            return yes > 0 && !notYet ? true : null;
        }

        /// <summary>
        /// An advisory read asked of the first configured provider only. Throws when that provider is not on Base, or
        /// when the read does.
        /// </summary>
        public static Task<T> AdvisoryPrimaryAsync<T>(Func<Web3, Task<T>> read) =>
            PrimaryAsync(read);

        /// <summary>
        /// An advisory read that gates an action (a mint's receipt, a pending mint, an account's balance): asked of each
        /// provider on Base in turn, the first that has an answer (not null) given. One provider reporting nothing, or
        /// nothing yet, no longer stops what the others show. Throws when none answered. (<see cref="AdvisoryHighestAsync"/>: the
        /// highest of all the answers, as for a balance one provider reports as nothing.)
        /// </summary>
        public static async Task<T> AdvisoryHighestAsync<T>(Func<Web3, Task<T>> read, Func<T, System.Numerics.BigInteger> value)
        {
            Exception? firstError = null;
            var answers = new List<T>();
            foreach (var url in DistinctProviders())
            {
                try
                {
                    if ((await CheckChainAsync(url)).Item1 != BaseProviderCheck.OnBase) continue;
                    if (await read(Client(url)) is { } answer) answers.Add(answer);
                }
                catch (Exception ex) { firstError ??= ex; }
            }
            if (answers.Count > 0) return answers.OrderByDescending(value).First();
            throw firstError ?? new BaseProviderException("No Base provider could be read.");
        }

        public static async Task<T> AdvisoryAnyAsync<T>(Func<Web3, Task<T>> read)
        {
            Exception? firstError = null;
            var answered = false;
            T? none = default;
            foreach (var url in DistinctProviders())
            {
                try
                {
                    if ((await CheckChainAsync(url)).Item1 != BaseProviderCheck.OnBase) continue;
                    var answer = await read(Client(url));
                    if (answer != null) return answer;
                    answered = true;
                }
                catch (Exception ex) { firstError ??= ex; }
            }
            if (answered) return none!;
            throw firstError ?? new BaseProviderException("No Base provider could be read.");
        }

        // ── Sending ──────────────────────────────────────────────────────────────────────

        /// <summary>
        /// A client that signs with <paramref name="account"/>, for a transaction this node sends to Base through the
        /// first configured provider and then waits on. What the transaction does is judged by the contract; what is
        /// read back through this client (gas, its receipt) is advisory. Throws when that provider is not on Base.
        /// </summary>
        public static async Task<Web3> SenderAsync(Account account) => new Web3(account, await FannedOutRpcAsync());

        /// <summary>A reader whose reads go as a send's do (<see cref="BaseSendFanOut"/>): a nonce two providers agree on, and so on.</summary>
        public static async Task<Web3> FannedOutReaderAsync() => new Web3(await FannedOutRpcAsync());

        private static async Task<Nethereum.JsonRpc.Client.RpcClient> FannedOutRpcAsync()
        {
            var url = BaseBridgeService.BaseRpcUrl;
            var (check, reason) = await CheckChainAsync(url);
            // With the fan-out, the first provider on Base that can be reached leads when the configured first cannot: one
            // provider down no longer stops every send.
            if (check != BaseProviderCheck.OnBase && SendFanOut)
                foreach (var other in DistinctProviders().Where(u => !string.Equals(u, url, StringComparison.OrdinalIgnoreCase)))
                    if ((await CheckChainAsync(other)).Item1 == BaseProviderCheck.OnBase) { (url, check) = (other, BaseProviderCheck.OnBase); break; }
            if (check != BaseProviderCheck.OnBase) throw new BaseProviderException($"Base cannot be sent to: {reason}");
            var rpc = Rpc(url);
            // Every provider on Base, not the first alone, takes what is sent and answers what it is built on (BaseSendFanOut).
            if (SendFanOut)
            {
                var others = new List<(string Url, Nethereum.JsonRpc.Client.IClient Client)>();
                foreach (var other in DistinctProviders().Where(u => !string.Equals(u, url, StringComparison.OrdinalIgnoreCase)))
                    if ((await CheckChainAsync(other)).Item1 == BaseProviderCheck.OnBase) others.Add((other, (Nethereum.JsonRpc.Client.IClient)Rpc(other)));
                if (others.Count > 0) rpc.OverridingRequestInterceptor = new BaseSendFanOut(others);
            }
            return rpc;
        }

        /// <summary>Whether sends go to every provider (<see cref="BaseSendFanOut"/>); an operator may turn it off to send through the first alone.</summary>
        public static bool SendFanOut = true;

        // ── How the providers are asked ──────────────────────────────────────────────────

        /// <summary>The tag a provider reads as its finalized block.</summary>
        private static BlockParameter FinalizedTag()
        {
            var tag = new BlockParameter();
            tag.SetValue(BlockParameter.BlockParameterType.finalized);
            return tag;
        }

        /// <summary>The block to read contract state at: <paramref name="block"/> by its number.</summary>
        private static BlockParameter At(BaseBlock block) => new((ulong)block.Number);

        /// <summary>The provider's finalized block, or null when it names none.</summary>
        private static async Task<BaseBlock?> FinalizedAsync(Web3 web3)
        {
            var block = await web3.Eth.Blocks.GetBlockWithTransactionsHashesByNumber.SendRequestAsync(FinalizedTag());
            if (block?.Number == null || string.IsNullOrEmpty(block.BlockHash)) return null;
            return new BaseBlock((long)block.Number.Value, block.BlockHash);
        }

        /// <summary>Asks the providers in their order, of the newest block, until one answers.</summary>
        private static async Task<BaseAnswer<T>> FirstAsync<T>(Func<Web3, Task<BaseAnswer<T>>> ask)
        {
            var last = NoProviderReason;
            foreach (var url in Providers())
            {
                try
                {
                    var (check, reason) = await CheckChainAsync(url);
                    if (check != BaseProviderCheck.OnBase) { last = reason; continue; }
                    var answer = await ask(Client(url));
                    if (answer.Answered) return answer;
                    last = answer.Reason;
                }
                catch (Exception ex) { last = ex.Message; }
            }
            return BaseAnswer<T>.No(last);
        }

        /// <summary>One provider's answer to an authorizing read, at its finalized block; no answer when it throws.</summary>
        private static async Task<BaseAnswer<(T Value, string Key)>> AskFinalAsync<T>(string url, Func<Web3, BaseBlock, Task<BaseAnswer<(T Value, string Key)>>> ask)
        {
            try
            {
                var (check, reason) = await CheckChainAsync(url);
                if (check != BaseProviderCheck.OnBase) return BaseAnswer<(T Value, string Key)>.No(reason);
                var web3 = Client(url);
                if (await FinalizedAsync(web3) is not { } finalized) return BaseAnswer<(T Value, string Key)>.No(NoFinalizedBlock);
                return await ask(web3, finalized);
            }
            catch (Exception ex) { return BaseAnswer<(T Value, string Key)>.No(ex.Message); }
        }

        /// <summary>
        /// Asks every provider at once, each at its own finalized block, and answers as soon as
        /// <see cref="RequiredAgreement"/> of them have given the same answer (the same key). When all have been heard
        /// and no answer has that many, there is none: <see cref="NoAgreement"/> when a provider did answer, otherwise
        /// the reason a provider gave for having none.
        /// </summary>
        private static Task<BaseAnswer<T>> AgreedAsync<T>(Func<Web3, BaseBlock, Task<BaseAnswer<(T Value, string Key)>>> ask) =>
            AgreeAsync(DistinctProviders().Select(url => AskFinalAsync(url, ask)));

        /// <summary>The answer <see cref="RequiredAgreement"/> of the providers' answers share (the same key), as soon as that many have.</summary>
        private static async Task<BaseAnswer<T>> AgreeAsync<T>(IEnumerable<Task<BaseAnswer<(T Value, string Key)>>> answers)
        {
            var pending = answers.ToList();
            var given = new Dictionary<string, int>(StringComparer.Ordinal);
            var answered = 0;
            var last = NoProviderReason;
            while (pending.Count > 0)
            {
                var done = await Task.WhenAny(pending);
                pending.Remove(done);
                var answer = await done;
                if (!answer.Answered) { last = answer.Reason; continue; }
                answered++;
                var count = given.TryGetValue(answer.Value.Key, out var n) ? n + 1 : 1;
                if (count >= RequiredAgreement) return BaseAnswer<T>.Yes(answer.Value.Value);
                given[answer.Value.Key] = count;
            }
            return BaseAnswer<T>.No(answered == 0 ? last : $"{NoAgreement} ({answered} answered)");
        }

        private static async Task<T> PrimaryAsync<T>(Func<Web3, Task<T>> read)
        {
            var url = BaseBridgeService.BaseRpcUrl;
            var (check, reason) = await CheckChainAsync(url);
            if (check != BaseProviderCheck.OnBase) throw new BaseProviderException($"Base cannot be read: {reason}");
            return await read(Client(url));
        }
    }
}
