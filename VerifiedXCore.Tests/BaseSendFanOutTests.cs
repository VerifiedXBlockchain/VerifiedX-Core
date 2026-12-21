using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using Nethereum.Hex.HexTypes;
using Nethereum.JsonRpc.Client;
using VerifiedXCore.Bitcoin.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A transaction this node sends to Base, and the reads it is built and judged on, go to every provider on Base: a
    /// signed transaction is sent when any provider takes it, a receipt is found at whichever provider has it, the nonce is
    /// the one two providers agree on and gas is the median. Through the first provider alone, one that dropped sends or
    /// misreported a nonce stopped every mint, refund, signer-set change and veto.
    /// </summary>
    public class BaseSendFanOutTests
    {
        /// <summary>A provider that answers each method as told, or throws.</summary>
        private sealed class Provider : IClient
        {
            public readonly Dictionary<string, Func<object?>> Answers = new();
            public readonly List<string> Asked = new();
            public RequestInterceptor OverridingRequestInterceptor { get; set; } = null!;
            private T Answer<T>(string method)
            {
                lock (Asked) Asked.Add(method);
                if (!Answers.TryGetValue(method, out var answer)) throw new RpcClientUnknownException("not answered");
                return (T)answer()!;
            }
            public Task<T> SendRequestAsync<T>(RpcRequest request, string route = null!) => Task.FromResult(Answer<T>(request.Method));
            public Task<T> SendRequestAsync<T>(string method, string route = null!, params object[] paramList) => Task.FromResult(Answer<T>(method));
            public Task SendRequestAsync(RpcRequest request, string route = null!) => Task.CompletedTask;
            public Task SendRequestAsync(string method, string route = null!, params object[] paramList) => Task.CompletedTask;
            public Task<RpcRequestResponseBatch> SendBatchRequestAsync(RpcRequestResponseBatch rpcRequestResponseBatch) => throw new NotSupportedException();
        }

        private static (BaseSendFanOut FanOut, Provider First, Provider Second, Provider Third) ThreeProviders()
        {
            var (first, second, third) = (new Provider(), new Provider(), new Provider());
            return (new BaseSendFanOut(new List<(string, IClient)> { ("https://two.example", second), ("https://three.example", third) }), first, second, third);
        }

        private static Task<T> Ask<T>(BaseSendFanOut fanOut, Provider first, string method) =>
            fanOut.HandleAsync(method, () => first.SendRequestAsync<T>(method), c => c.SendRequestAsync<T>(method));

        [Fact]
        public async Task ASignedTransaction_IsSentWhenAnyProviderTakesIt_AndRefusedOnlyWhenEveryOneRefuses()
        {
            var (fanOut, first, second, third) = ThreeProviders();
            second.Answers["eth_sendRawTransaction"] = () => "0xhash";                     // the first and third refuse
            Assert.Equal("0xhash", await Ask<string>(fanOut, first, "eth_sendRawTransaction"));
            await Task.Delay(50);
            Assert.All(new[] { first, second, third }, p => Assert.Contains("eth_sendRawTransaction", p.Asked));  // every one was sent it

            var (none, a, _, _) = ThreeProviders();
            await Assert.ThrowsAnyAsync<Exception>(() => Ask<string>(none, a, "eth_sendRawTransaction"));
        }

        [Fact]
        public async Task AReceipt_IsFoundAtWhicheverProviderHasIt()
        {
            var (fanOut, first, second, third) = ThreeProviders();
            first.Answers["eth_getTransactionReceipt"] = () => null;                       // dropped: it never saw it mined
            third.Answers["eth_getTransactionReceipt"] = () => "receipt";
            Assert.Equal("receipt", await Ask<string>(fanOut, first, "eth_getTransactionReceipt"));
        }

        [Fact]
        public async Task TheNonce_IsTheOneTwoProvidersAgreeOn_AndGasTheMedian()
        {
            var (fanOut, first, second, third) = ThreeProviders();
            first.Answers["eth_getTransactionCount"] = () => new HexBigInteger(new BigInteger(99));   // a lying first provider
            second.Answers["eth_getTransactionCount"] = () => new HexBigInteger(new BigInteger(7));
            third.Answers["eth_getTransactionCount"] = () => new HexBigInteger(new BigInteger(7));
            Assert.Equal(new BigInteger(7), (await Ask<HexBigInteger>(fanOut, first, "eth_getTransactionCount")).Value);

            first.Answers["eth_estimateGas"] = () => new HexBigInteger(new BigInteger(10_000_000));
            second.Answers["eth_estimateGas"] = () => new HexBigInteger(new BigInteger(60_000));
            third.Answers["eth_estimateGas"] = () => new HexBigInteger(new BigInteger(61_000));
            Assert.Equal(new BigInteger(61_000), (await Ask<HexBigInteger>(fanOut, first, "eth_estimateGas")).Value);
        }

        /// <summary>
        /// A send's fee is worked out from the latest block's base fee: the block given is the one whose base fee is the
        /// median of the providers'. From the first provider alone, one naming a huge base fee priced every send beyond the
        /// sender's balance, and the honest providers refused it.
        /// </summary>
        [Fact]
        public async Task TheBlockASendsFeeIsWorkedOutFrom_CarriesTheMedianBaseFee()
        {
            var (fanOut, first, second, third) = ThreeProviders();
            Nethereum.RPC.Eth.DTOs.BlockWithTransactionHashes Block(long baseFee) => new() { BaseFeePerGas = new HexBigInteger(new BigInteger(baseFee)), Number = new HexBigInteger(1) };
            first.Answers["eth_getBlockByNumber"] = () => Block(1_000_000_000_000);       // a lying first provider
            second.Answers["eth_getBlockByNumber"] = () => Block(50_000_000);
            third.Answers["eth_getBlockByNumber"] = () => Block(51_000_000);
            var block = await Ask<Nethereum.RPC.Eth.DTOs.BlockWithTransactionHashes>(fanOut, first, "eth_getBlockByNumber");
            Assert.Equal(new BigInteger(51_000_000), block.BaseFeePerGas.Value);

            // A block with no base fee (before London) is taken as found.
            var (plain, a, _, _) = ThreeProviders();
            a.Answers["eth_getBlockByNumber"] = () => new Nethereum.RPC.Eth.DTOs.BlockWithTransactionHashes { Number = new HexBigInteger(2) };
            Assert.Equal(new BigInteger(2), (await Ask<Nethereum.RPC.Eth.DTOs.BlockWithTransactionHashes>(plain, a, "eth_getBlockByNumber")).Number.Value);
        }
    }
}
