using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.ElectrumX;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// What an answer of a Bitcoin server costs the client grows with the answer's length and no faster: how often it is copied
    /// is counted, not timed. An answer is whole when its line ends, however it was cut up on the way, and a server
    /// cut off in the middle of a long answer is not taken for one that is down.
    /// </summary>
    [Collection("DbContextSequential")]
    public class ElectrumLongAnswerTests
    {
        private static readonly string Txid = new('b', 64);

        /// <summary>Answers one request with <paramref name="pieces"/>, each sent on its own, and keeps the connection open.</summary>
        private static async Task<T> Against<T>(IEnumerable<byte[]> pieces, Func<Client, Task<T>> ask, bool oneByOne = false)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var asked = new TaskCompletionSource();
            var serve = Task.Run(async () =>
            {
                try
                {
                    using var socket = await listener.AcceptTcpClientAsync();
                    socket.NoDelay = true;
                    var stream = socket.GetStream();
                    await stream.ReadAsync(new byte[4096]);
                    foreach (var piece in pieces)
                    {
                        await stream.WriteAsync(piece);
                        if (oneByOne) await Task.Delay(15);
                    }
                    await asked.Task;
                }
                catch { /* the client had enough */ }
            });
            try { return await ask(new Client("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port, false)); }
            finally
            {
                asked.TrySetResult();
                await serve;
                listener.Stop();
            }
        }

        private static byte[] Raw(int length) => Encoding.UTF8.GetBytes("{\"jsonrpc\":\"2.0\",\"id\":1,\"result\":\"" + new string('a', length) + "\"}\n");

        [Fact]
        public async Task AnAnswer_IsCopiedAFewTimes_HoweverLongItIs()
        {
            await Against(new[] { Raw(1_000) }, c => c.GetRawTx(Txid)); // what is made once for the process
            foreach (var length in new[] { 500_000, 2_000_000, 8_000_000 })
            {
                var answer = Raw(length);
                var before = GC.GetTotalAllocatedBytes(true);
                var got = await Against(new[] { answer }, async c =>
                {
                    var tx = await c.GetRawTx(Txid);
                    Assert.True(c.LastCallSucceeded, c.LastFailure);
                    Assert.Equal(answer.Length, c.LastAnswerBytes);
                    return tx;
                });
                var made = GC.GetTotalAllocatedBytes(true) - before;
                Assert.Equal(length, got.RawTx.Length);
                Assert.True(made < 24L * length, $"{made / length} bytes made for each of the {length} characters");
            }
        }

        [Fact]
        public async Task AnAnswerCutAnywhere_IsWhole_WhenItsLineEnds()
        {
            const string message = "no such transaction: \u00e9\u4e2d } ]";
            var whole = Encoding.UTF8.GetBytes("{\"jsonrpc\":\"2.0\",\"id\":1,\"error\":{\"code\":2,\"message\":\"" + message + "\"}}\n");
            var failure = await Against(whole.Select(b => new[] { b }), async c =>
            {
                await c.GetConfirms(Txid);
                Assert.True(c.LastCallAnswered);
                Assert.False(c.LastCallSucceeded);
                return c.LastFailure;
            }, oneByOne: true);
            Assert.Equal($"server error 2: {message}", failure);

            // What a server sends after it is no part of it.
            var confirms = await Against(new[] { Encoding.UTF8.GetBytes("{\"id\":1,\"result\":{\"confirmations\":7}}\n{\"method\":\"x\"}\n") }, c => c.GetConfirms(Txid));
            Assert.Equal(7, confirms);
        }

        [Fact]
        public async Task ALineThatIsNoAnswer_IsRefusedAtOnce()
        {
            await Against(new[] { Encoding.UTF8.GetBytes("{\"id\":1,\"result\":{\n") }, async c =>
            {
                c.RequestTimeout = TimeSpan.FromSeconds(8);
                Assert.Equal(-1, await c.GetConfirms(Txid));
                Assert.False(c.LastCallAnswered);
                Assert.StartsWith("malformed answer", c.LastFailure);
                return 0;
            });
        }
    }
}
