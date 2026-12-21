using System;
using System.Collections.Generic;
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

        /// <summary>A provider that answers every request with the same bytes, made before it is asked: what a read allocates is the reader's own.</summary>
        private sealed class FixedAnswer : IDisposable
        {
            private readonly System.Net.Sockets.TcpListener _listener = new(System.Net.IPAddress.Loopback, 0);
            private readonly byte[] _reply;
            public string Url { get; }
            public FixedAnswer(string body)
            {
                var bytes = System.Text.Encoding.UTF8.GetBytes(body);
                var head = System.Text.Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n");
                _reply = head.Concat(bytes).ToArray();
                _listener.Start();
                Url = $"http://127.0.0.1:{((System.Net.IPEndPoint)_listener.LocalEndpoint).Port}/";
                _ = Task.Run(async () =>
                {
                    while (true)
                    {
                        System.Net.Sockets.TcpClient client;
                        try { client = await _listener.AcceptTcpClientAsync(); } catch { return; }
                        _ = Task.Run(async () =>
                        {
                            using (client)
                            {
                                try
                                {
                                    var stream = client.GetStream();
                                    var buffer = new byte[64 * 1024];
                                    await stream.ReadAsync(buffer); // the request is small and not looked at
                                    await stream.WriteAsync(_reply);
                                }
                                catch { }
                            }
                        });
                    }
                });
            }
            public void Dispose() { try { _listener.Stop(); } catch { } }
        }

        private static string Answer(JToken result) => new JObject { ["jsonrpc"] = "2.0", ["id"] = 1, ["result"] = result }.ToString(Newtonsoft.Json.Formatting.None);

        private static NewFilterInput OneBlock() => new()
        {
            FromBlock = new BlockParameter(new HexBigInteger(900)), ToBlock = new BlockParameter(new HexBigInteger(900)), Address = new[] { Contract },
        };

        /// <summary>
        /// A one-block read's logs are read as they arrive and each is read into its burn at once, as the burn watch reads
        /// them, its text let go: an answer of many long, well-formed burns costs a few times its length while it is read
        /// and holds about its length after, where the RPC library held the whole answer, its tree of tokens and every
        /// log's text at once.
        /// </summary>
        [Fact]
        public async Task ALongOneBlockAnswer_IsReadAsItArrives_AndHoldsAboutItsLength()
        {
            var destination = "tb1q" + new string('q', 16 * 1024);
            var body = Answer(new JArray(Enumerable.Range(0, 400).Select(i =>
                FakeBaseRpc.BurnLog("0x" + i.ToString("x").PadLeft(64, '0'), Contract, vfxExit: false, 30_000, destination, VerifiedXCore.Globals.BaseEvmChainId))));
            using var provider = new FixedAnswer(body);
            var limit = 4L * body.Length;
            var burns = new Nethereum.Web3.Web3(provider.Url).Eth.GetEvent<BaseBridgeExitWatchService.BTCExitBurnedEventDTO>(Contract);
            Task<List<Nethereum.Contracts.EventLog<BaseBridgeExitWatchService.BTCExitBurnedEventDTO>>> Read() =>
                BaseRpc.StreamedLogsAsync(provider.Url, OneBlock(), limit, log =>
                {
                    var burn = burns.DecodeAllEventsForEvent(new[] { log }).FirstOrDefault();
                    if (burn?.Log != null) burn.Log.Data = null;
                    return burn;
                });

            await Read(); // what a first call sets up once is not counted
            GC.Collect();
            GC.WaitForPendingFinalizers();
            var heldBefore = GC.GetTotalMemory(forceFullCollection: true);
            var allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
            var read = await Read();
            var allocated = GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore;
            var held = GC.GetTotalMemory(forceFullCollection: true) - heldBefore;

            Assert.Equal(400, read.Count);
            Assert.Equal(destination, read[0].Event.BtcDestination);
            Assert.True(allocated < 8L * body.Length, $"reading allocated {allocated:N0} bytes for an answer of {body.Length:N0}");
            Assert.True(held < 3L * body.Length / 2, $"the burns read hold {held:N0} bytes for an answer of {body.Length:N0}");
            GC.KeepAlive(read);
        }

        /// <summary>
        /// A streamed read keeps the limits a read has: an answer longer than the limit fails, and so does a log with a
        /// field that is not a text (a list or an object), which is refused rather than read into a tree.
        /// </summary>
        [Fact]
        public async Task AStreamedRead_RefusesAnAnswerOverItsLimit_AndALogWithAFieldThatIsNoText()
        {
            var body = Answer(new JArray(Enumerable.Range(0, 8).Select(i => Log(16 * 1024))));
            using (var provider = new FixedAnswer(body))
            {
                await Assert.ThrowsAnyAsync<Exception>(() => BaseRpc.StreamedLogsAsync(provider.Url, OneBlock(), body.Length / 2));
                Assert.Equal(8, (await BaseRpc.StreamedLogsAsync(provider.Url, OneBlock(), body.Length)).Length);
            }

            var nested = Log(64);
            nested["data"] = new JArray(Enumerable.Range(0, 1_000).Select(_ => new JArray(new JArray(), new JArray())));
            using (var provider = new FixedAnswer(Answer(new JArray(nested))))
                await Assert.ThrowsAsync<FormatException>(() => BaseRpc.StreamedLogsAsync(provider.Url, OneBlock(), 1024 * 1024));

            var listedTopic = Log(64);
            listedTopic["topics"] = new JArray { new JArray("0x" + new string('d', 64)) };
            using (var provider = new FixedAnswer(Answer(new JArray(listedTopic))))
                await Assert.ThrowsAsync<FormatException>(() => BaseRpc.StreamedLogsAsync(provider.Url, OneBlock(), 1024 * 1024));

            using (var provider = new FixedAnswer(new JObject { ["jsonrpc"] = "2.0", ["id"] = 1, ["error"] = new JObject { ["code"] = -32005, ["message"] = "query returned more than 10000 results" } }.ToString()))
                await Assert.ThrowsAsync<Nethereum.JsonRpc.Client.RpcResponseException>(() => BaseRpc.StreamedLogsAsync(provider.Url, OneBlock(), 1024 * 1024));
        }

        /// <summary>
        /// The most data one log can carry on Base, in bytes: a transaction is held to 2^24 gas, a deposit from Ethereum to
        /// 20 million, and a log pays 375 gas, 8 gas a byte of its data, and for the memory the data is built in 3 gas a
        /// word and the square of the words over 512, besides the 21,000 every transaction pays. Calldata and topics,
        /// which cost more, are left out, so this is more than any log can carry.
        /// </summary>
        private static long LongestLogDataOnBase()
        {
            const long transactionGasCap = 20_000_000; // a deposit's; above 2^24, an ordinary transaction's
            long longest = 0;
            for (long words = 1; ; words++)
            {
                var gas = 21_000 + 375 + 8 * 32 * words + 3 * words + words * words / 512;
                if (gas > transactionGasCap) return longest;
                longest = 32 * words;
            }
        }

        private static long AllocatedBy(Func<Task> read)
        {
            read().GetAwaiter().GetResult(); // what a first call sets up once is not counted
            GC.Collect();
            GC.WaitForPendingFinalizers();
            var before = GC.GetTotalAllocatedBytes(precise: true);
            read().GetAwaiter().GetResult();
            return GC.GetTotalAllocatedBytes(precise: true) - before;
        }

        /// <summary>
        /// A one-block answer within its length limit whose one log carries a data text four times the longest text read
        /// is refused, and reading it allocates about what the longest text costs, not what the long one would: the
        /// JSON reader is handed no more of it than that. A log carrying the most data a Base transaction can pay for is
        /// read whole, and the longest text read is above it.
        /// </summary>
        [Fact]
        public async Task AOneBlockAnswerWithOneTextLongerThanALogCanCarry_IsRefused_BeforeItIsGatheredWhole()
        {
            var longest = LongestLogDataOnBase();
            Assert.InRange(longest, 1_700_000, 1_800_000);
            Assert.True(2 + 2 * longest < BaseRpc.MaxAnswerTextChars, $"a log's data of {longest:N0} bytes is not read");

            // The most a log can carry is read whole.
            var full = Log(0);
            full["data"] = "0x" + new string('0', (int)(2 * longest));
            var fullBody = Answer(new JArray(full));
            using (var provider = new FixedAnswer(fullBody))
            {
                var read = Assert.Single(await BaseRpc.StreamedLogsAsync(provider.Url, OneBlock(), BaseRpc.MaxOneBlockAnswerBytes));
                Assert.Equal(2 + 2 * longest, read.Data.Length);
            }

            // One four times the longest text read is refused, at a cost set by the longest text, not by its own length.
            var over = Log(0);
            var overChars = 4L * BaseRpc.MaxAnswerTextChars;
            over["data"] = "0x" + new string('0', (int)overChars - 2);
            var overBody = Answer(new JArray(over));
            Assert.True(overBody.Length < BaseRpc.MaxOneBlockAnswerBytes);
            using (var provider = new FixedAnswer(overBody))
            {
                var thrown = await Assert.ThrowsAsync<System.Net.Http.HttpRequestException>(() => BaseRpc.StreamedLogsAsync(provider.Url, OneBlock(), BaseRpc.MaxOneBlockAnswerBytes));
                Assert.Contains("text longer than", thrown.Message);
                var allocated = AllocatedBy(() => Assert.ThrowsAsync<System.Net.Http.HttpRequestException>(() => BaseRpc.StreamedLogsAsync(provider.Url, OneBlock(), BaseRpc.MaxOneBlockAnswerBytes)));
                // Held to the limit, the reader's buffer grows by doubling up to it: about eight bytes a character of the
                // limit. Gathered whole, the same answer allocated about 170 MB, ten times this bound (measured 19 Dec).
                Assert.True(allocated < 10L * BaseRpc.MaxAnswerTextChars, $"refusing a text of {overChars:N0} characters allocated {allocated:N0} bytes");
            }
        }

        /// <summary>
        /// The limit holds for every text of the answer, not only the fields a log is read for: a log field that is passed
        /// over, a receipt field passed over, and a field's name. A number or other bare token longer than any Base sends
        /// is refused too, as is a comment. Each answer is otherwise well formed and its length within the limit.
        /// </summary>
        [Fact]
        public async Task AnyTextOfTheAnswerLongerThanTheLimit_IsRefused_ThoughItIsPassedOver()
        {
            var prior = BaseRpc.MaxAnswerTextChars;
            BaseRpc.MaxAnswerTextChars = 64 * 1024;
            try
            {
                var longText = new string('a', 64 * 1024 + 1);
                var atTheLimit = new string('a', 64 * 1024);
                async Task<int> Logs(JObject log)
                {
                    using var provider = new FixedAnswer(Answer(new JArray(log)));
                    return (await BaseRpc.StreamedLogsAsync(provider.Url, OneBlock(), 4 * 1024 * 1024)).Length;
                }
                async Task<int> ReceiptLogs(string body)
                {
                    using var provider = new FixedAnswer(body);
                    return (await BaseRpc.StreamedReceiptLogsAsync<FilterLog>(provider.Url, "0x" + new string('c', 64), 4 * 1024 * 1024, log => log)).Logs.Count;
                }

                var passedOver = Log(64);
                passedOver["note"] = longText;
                await Assert.ThrowsAsync<System.Net.Http.HttpRequestException>(() => Logs(passedOver));
                passedOver["note"] = atTheLimit;
                Assert.Equal(1, await Logs(passedOver));

                var longName = Log(64);
                longName[longText] = 1;
                await Assert.ThrowsAsync<System.Net.Http.HttpRequestException>(() => Logs(longName));

                var escaped = Log(64);
                escaped["note"] = new string('"', 64 * 1024); // each sent as two characters
                await Assert.ThrowsAsync<System.Net.Http.HttpRequestException>(() => Logs(escaped));

                var bareNumber = Log(64);
                bareNumber["note"] = new JRaw(new string('9', BaseRpc.MaxAnswerBareTokenChars + 1));
                await Assert.ThrowsAsync<System.Net.Http.HttpRequestException>(() => Logs(bareNumber));
                bareNumber["note"] = new JRaw(new string('9', 64));
                Assert.Equal(1, await Logs(bareNumber));

                var receipt = FakeBaseRpc.Receipt("0x" + new string('c', 64), true, Log(64));
                Assert.Equal(1, await ReceiptLogs(Answer(receipt)));
                receipt["logsBloom"] = "0x" + longText;
                await Assert.ThrowsAsync<System.Net.Http.HttpRequestException>(() => ReceiptLogs(Answer(receipt)));

                // What the JSON reader takes but JSON does not have is refused: a comment, a text in single quotes (which
                // would hold a long text in pieces between its spaces, or hide a double quote and put the count out of step
                // with the reader), and the reader's other tokens.
                var spaced = string.Join(' ', Enumerable.Repeat(new string('a', 200), 400));
                foreach (var notJson in new[]
                {
                    "/* " + atTheLimit + " */", "'" + spaced + "'", "'\"', \"" + longText + "\"", "NaN", "Infinity", "undefined", "new Date(1)",
                })
                {
                    var body = Answer(new JArray(Log(64))).Replace("\"removed\":false", "\"removed\":false,\"note\":" + notJson, StringComparison.Ordinal);
                    Assert.Contains(notJson, body);
                    using var provider = new FixedAnswer(body);
                    await Assert.ThrowsAsync<FormatException>(() => BaseRpc.StreamedLogsAsync(provider.Url, OneBlock(), 4 * 1024 * 1024));
                }

                // And what JSON has outside a text is read: numbers in every form, true, false, null, and whitespace.
                var allowed = Answer(new JArray(Log(64))).Replace("\"removed\":false", "\"removed\":false,\"n\":[-1.5e+3, 0, 2E-2, true, false, null]\r\n\t", StringComparison.Ordinal);
                using (var provider = new FixedAnswer(allowed))
                    Assert.Single(await BaseRpc.StreamedLogsAsync(provider.Url, OneBlock(), 4 * 1024 * 1024));
            }
            finally { BaseRpc.MaxAnswerTextChars = prior; }
        }

        /// <summary>
        /// A receipt read for its logs is a whole answer with its list of logs: an empty object, a receipt without the list,
        /// an answer cut off in its logs or after them, or one that goes on past its end, are refused, not read as a receipt
        /// with no logs. A whole receipt with no logs is read as one.
        /// </summary>
        [Fact]
        public async Task AReceiptWithoutItsLogs_OrAnAnswerNotWhole_IsRefused_NotReadAsEmpty()
        {
            var receipt = FakeBaseRpc.Receipt("0x" + new string('c', 64), true, FakeBaseRpc.BurnLog("0x" + new string('c', 64), Contract, vfxExit: false, 30_000, "bc1qdest", VerifiedXCore.Globals.BaseEvmChainId));
            var whole = Answer(receipt);
            async Task<int> Read(string body)
            {
                using var provider = new FixedAnswer(body);
                return (await BaseRpc.StreamedReceiptLogsAsync<FilterLog>(provider.Url, "0x" + new string('c', 64), 1024 * 1024, log => log)).Logs.Count;
            }

            Assert.Equal(1, await Read(whole));
            var noLogs = (JObject)receipt.DeepClone();
            noLogs["logs"] = new JArray();
            Assert.Equal(0, await Read(Answer(noLogs)));

            await Assert.ThrowsAsync<FormatException>(() => Read(Answer(new JObject())));
            var withoutList = (JObject)receipt.DeepClone();
            withoutList.Remove("logs");
            await Assert.ThrowsAsync<FormatException>(() => Read(Answer(withoutList)));
            var cutInLogs = whole[..(whole.IndexOf("\"logs\"", StringComparison.Ordinal) + 40)];
            await Assert.ThrowsAnyAsync<Exception>(() => Read(cutInLogs));
            var cutAfterLogs = whole[..(whole.Length - 2)];
            await Assert.ThrowsAnyAsync<Exception>(() => Read(cutAfterLogs));
            await Assert.ThrowsAnyAsync<Exception>(() => Read(whole + "{\"more\":1}"));
            await Assert.ThrowsAsync<BaseProviderException>(() => Read(Answer(JValue.CreateNull())));
        }
    }
}
