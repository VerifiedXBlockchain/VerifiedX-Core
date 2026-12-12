using System;
using System.Linq;
using System.Threading.Tasks;
using Nethereum.Hex.HexTypes;
using Nethereum.RPC.Eth.DTOs;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// What the node asks a Base provider for is short, and an answer is read no further than
    /// <see cref="BaseRpc.MaxAnswerBytes"/>. The RPC library set no limit, so a provider could answer the burn watch's
    /// reads with as much as it could send before the call timed out, and the node held all of it and built it into
    /// objects, in every poll. A longer answer fails that provider's read, and the other providers are read as before.
    /// </summary>
    [Collection("DbContextSequential")]
    public class BaseProviderAnswerSizeTests : BaseProviderTestBase
    {
        private static JObject Log(int dataBytes) => new()
        {
            ["address"] = Contract, ["blockHash"] = "0x" + new string('b', 64), ["blockNumber"] = "0x384", ["logIndex"] = "0x0",
            ["transactionHash"] = "0x" + new string('c', 64), ["transactionIndex"] = "0x0", ["removed"] = false,
            ["topics"] = new JArray("0x" + new string('d', 64)), ["data"] = "0x" + new string('0', 2 * dataBytes),
        };

        [Fact]
        public async Task AProviderThatAnswersWithMoreThanAnAnswerHolds_FailsItsRead_AndTheOthersAreRead()
        {
            var prior = BaseRpc.MaxAnswerBytes;
            BaseRpc.MaxAnswerBytes = 256 * 1024;
            try
            {
                var providers = Providers(3);
                // Well-formed logs, as many as make the answer several times what an answer holds.
                providers[0].On = (method, _) => method == "eth_getLogs" ? new JArray(Enumerable.Range(0, 16).Select(_ => Log(32 * 1024))) : null;
                providers[1].On = (method, _) => method == "eth_getLogs" ? new JArray(Log(64)) : null;
                var range = new NewFilterInput
                {
                    FromBlock = new BlockParameter(new HexBigInteger(900)), ToBlock = new BlockParameter(new HexBigInteger(900)), Address = new[] { Contract },
                };

                var reads = await BaseRpc.AuthorizingEachAsync(providers.Select(p => p.Url), web3 => web3.Eth.Filters.GetLogs.SendRequestAsync(range));

                Assert.Equal(1, providers[0].CallsTo("eth_getLogs"));
                Assert.False(reads[0].Read);
                Assert.Null(reads[0].Value);
                Assert.True(reads[1].Read, reads[1].Reason);
                Assert.Single(reads[1].Value!);
                Assert.True(reads[2].Read, reads[2].Reason);
                Assert.Empty(reads[2].Value!);

                // An answer under the limit from the same provider is read.
                providers[0].On = (method, _) => method == "eth_getLogs" ? new JArray(Enumerable.Range(0, 2).Select(_ => Log(32 * 1024))) : null;
                reads = await BaseRpc.AuthorizingEachAsync(providers.Select(p => p.Url), web3 => web3.Eth.Filters.GetLogs.SendRequestAsync(range));
                Assert.True(reads[0].Read, reads[0].Reason);
                Assert.Equal(2, reads[0].Value!.Length);
            }
            finally { BaseRpc.MaxAnswerBytes = prior; }
        }

        /// <summary>
        /// One block's events are as long as its gas pays for. A read the caller says is of one block takes an answer up
        /// to the longer limit it names, and no other read does.
        /// </summary>
        [Fact]
        public async Task AReadOfOneBlock_TakesALongerAnswer_AndOnlyThatReadDoes()
        {
            var prior = BaseRpc.MaxAnswerBytes;
            BaseRpc.MaxAnswerBytes = 256 * 1024;
            try
            {
                var providers = Providers(2);
                foreach (var p in providers)
                    p.On = (method, _) => method == "eth_getLogs" ? new JArray(Enumerable.Range(0, 16).Select(_ => Log(32 * 1024))) : null;
                var block = new NewFilterInput
                {
                    FromBlock = new BlockParameter(new HexBigInteger(900)), ToBlock = new BlockParameter(new HexBigInteger(900)), Address = new[] { Contract },
                };

                var wide = await BaseRpc.AuthorizingEachAsync(providers.Select(p => p.Url), web3 => web3.Eth.Filters.GetLogs.SendRequestAsync(block));
                Assert.All(wide, r => Assert.False(r.Read));

                var one = await BaseRpc.AuthorizingEachAsync(providers.Select(p => p.Url), web3 => web3.Eth.Filters.GetLogs.SendRequestAsync(block), maxAnswerBytes: 4 * 1024 * 1024);
                Assert.All(one, r => Assert.True(r.Read, r.Reason));
                Assert.All(one, r => Assert.Equal(16, r.Value!.Length));

                // And that read's own limit holds too.
                var over = await BaseRpc.AuthorizingEachAsync(providers.Select(p => p.Url), web3 => web3.Eth.Filters.GetLogs.SendRequestAsync(block), maxAnswerBytes: 512 * 1024);
                Assert.All(over, r => Assert.False(r.Read));
            }
            finally { BaseRpc.MaxAnswerBytes = prior; }
        }
    }
}
