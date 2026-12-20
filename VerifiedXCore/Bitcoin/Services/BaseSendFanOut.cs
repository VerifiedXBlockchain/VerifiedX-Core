using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Nethereum.Hex.HexTypes;
using Nethereum.JsonRpc.Client;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Bitcoin.Services
{
    /// <summary>
    /// What a transaction this node sends to Base, and the reads it is built and judged on, ask of the providers: every one
    /// of them, not the first alone. A signed transaction goes to every provider and is sent when any takes it; its receipt
    /// and the transaction are looked for at each in turn; its nonce is the one two providers agree on (else the first's);
    /// its gas and fee figures are the median of those that answer. Through the first provider alone, a provider that
    /// dropped what it was sent, or misreported a nonce or a fee, stopped every mint, refund, signer-set change and veto of
    /// every node that kept the default order. A transaction is signed once, so sending it to several cannot spend twice.
    /// Node-local.
    /// </summary>
    internal sealed class BaseSendFanOut : RequestInterceptor
    {
        private readonly IReadOnlyList<(string Url, IClient Client)> _others;

        public BaseSendFanOut(IReadOnlyList<(string Url, IClient Client)> others) => _others = others;

        public override async Task<object> InterceptSendRequestAsync<T>(Func<RpcRequest, string, Task<T>> interceptedSendRequestAsync, RpcRequest request, string route = null!) =>
            (await HandleAsync(request.Method, () => interceptedSendRequestAsync(request, route), c => c.SendRequestAsync<T>(request, route)))!;

        public override async Task<object> InterceptSendRequestAsync<T>(Func<string, string, object[], Task<T>> interceptedSendRequestAsync, string method, string route = null!, params object[] paramList) =>
            (await HandleAsync(method, () => interceptedSendRequestAsync(method, route, paramList), c => c.SendRequestAsync<T>(method, route, paramList)))!;

        internal async Task<T> HandleAsync<T>(string method, Func<Task<T>> first, Func<IClient, Task<T>> other)
        {
            var all = new List<(string Name, Func<Task<T>> Ask)> { ("first", first) };
            all.AddRange(_others.Select(o => (BaseRpcHost(o.Url), (Func<Task<T>>)(() => other(o.Client)))));
            switch (method)
            {
                case "eth_sendRawTransaction":
                    return await AnyTakesAsync(all);
                case "eth_getTransactionReceipt":
                case "eth_getTransactionByHash":
                    return await FirstFoundAsync(all);
                case "eth_getTransactionCount":
                    return await AgreedOrFirstAsync(all);
                case "eth_estimateGas":
                case "eth_gasPrice":
                case "eth_maxPriorityFeePerGas":
                    return await MedianAsync(all);
                case "eth_getBlockByNumber":
                    // The fee a send is given is worked out from the block's base fee: one provider cannot set it.
                    return await MedianBaseFeeAsync(all);
                default:
                    return await FirstFoundAsync(all, nullIsAnAnswer: true);
            }
        }

        private static string BaseRpcHost(string url) => Uri.TryCreate(url, UriKind.Absolute, out var u) ? u.Host : "provider";

        /// <summary>Sent to every provider at once; sent when any takes it. "Base answered no" only when every one refused.</summary>
        private static async Task<T> AnyTakesAsync<T>(List<(string Name, Func<Task<T>> Ask)> all)
        {
            var tasks = all.Select(a => Task.Run(a.Ask)).ToList();
            var pending = tasks.ToList();
            Exception? firstError = null;
            while (pending.Count > 0)
            {
                var done = await Task.WhenAny(pending);
                pending.Remove(done);
                if (done.Status == TaskStatus.RanToCompletion && done.Result != null)
                {
                    // The rest finish on their own; a refusal from one is only logged.
                    foreach (var rest in pending)
                        _ = rest.ContinueWith(t => { if (t.IsFaulted) ErrorLogUtility.LogError($"[BaseRpc] A provider did not take a transaction others took: {t.Exception?.GetBaseException().Message}", "BaseSendFanOut"); },
                            TaskScheduler.Default);
                    return done.Result;
                }
                firstError ??= done.Exception?.GetBaseException();
            }
            throw firstError ?? new InvalidOperationException("No Base provider took the transaction.");
        }

        /// <summary>Asked of each in turn; the first answer that is not empty (or, for other reads, the first answer).</summary>
        private static async Task<T> FirstFoundAsync<T>(List<(string Name, Func<Task<T>> Ask)> all, bool nullIsAnAnswer = false)
        {
            Exception? firstError = null;
            var answered = false;
            T? found = default;
            foreach (var (_, ask) in all)
            {
                try
                {
                    var answer = await ask();
                    if (answer != null) return answer;
                    if (!answered) { answered = true; found = answer; }
                    if (nullIsAnAnswer) return answer;
                }
                catch (Exception ex) { firstError ??= ex; }
            }
            if (answered) return found!;
            throw firstError ?? new InvalidOperationException("No Base provider answered.");
        }

        /// <summary>The answer two providers give alike; else the first provider's (one provider configured answers alone).</summary>
        private static async Task<T> AgreedOrFirstAsync<T>(List<(string Name, Func<Task<T>> Ask)> all)
        {
            var answers = await Task.WhenAll(all.Select(async a => { try { return (Ok: true, Value: await a.Ask()); } catch { return (Ok: false, Value: default(T)!); } }));
            var agreed = answers.Where(a => a.Ok && a.Value != null).GroupBy(a => Key(a.Value)).FirstOrDefault(g => g.Count() >= BaseRpc.RequiredAgreement);
            if (agreed != null) return agreed.First().Value;
            return await all[0].Ask();
        }

        /// <summary>The median of the providers' numeric answers: one provider cannot set it. The first's when none is a number.</summary>
        private static async Task<T> MedianAsync<T>(List<(string Name, Func<Task<T>> Ask)> all)
        {
            var answers = await Task.WhenAll(all.Select(async a => { try { return (Ok: true, Value: await a.Ask()); } catch { return (Ok: false, Value: default(T)!); } }));
            var numbers = answers.Where(a => a.Ok && a.Value is HexBigInteger).Select(a => a.Value).OrderBy(v => ((HexBigInteger)(object)v!).Value).ToList();
            if (numbers.Count > 0) return numbers[(numbers.Count - 1) / 2];
            return await all[0].Ask();
        }

        /// <summary>
        /// The block whose base fee is the median of the providers' blocks that carry one: the base fee a send's fee is worked
        /// out from (a provider naming a huge one priced every send beyond the sender's balance, which the honest providers
        /// refused). The first block found when none carries one.
        /// </summary>
        private static async Task<T> MedianBaseFeeAsync<T>(List<(string Name, Func<Task<T>> Ask)> all)
        {
            var answers = await Task.WhenAll(all.Select(async a => { try { return (Ok: true, Value: await a.Ask()); } catch { return (Ok: false, Value: default(T)!); } }));
            var priced = answers.Where(a => a.Ok && a.Value is Nethereum.RPC.Eth.DTOs.Block { BaseFeePerGas: not null })
                .Select(a => a.Value).OrderBy(v => ((Nethereum.RPC.Eth.DTOs.Block)(object)v!).BaseFeePerGas.Value).ToList();
            if (priced.Count > 0) return priced[(priced.Count - 1) / 2];
            var found = answers.FirstOrDefault(a => a.Ok && a.Value != null);
            if (found.Ok) return found.Value;
            return await FirstFoundAsync(all, nullIsAnAnswer: true);
        }

        private static string Key<T>(T value) => value is HexBigInteger h ? h.Value.ToString() : Newtonsoft.Json.JsonConvert.SerializeObject(value);
    }
}
