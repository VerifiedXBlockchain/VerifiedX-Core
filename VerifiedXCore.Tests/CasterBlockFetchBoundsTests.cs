using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A caster asking another caster for a round's block waits no longer than the round's deadline for asking, and reads
    /// no more than a block can be: a caster that takes the request and never answers, or answers with far more than a
    /// block, holds the round neither for minutes nor in memory.
    /// </summary>
    [Collection("DbContextSequential")]
    public class CasterBlockFetchBoundsTests : IDisposable
    {
        private const long Height = 5_000;

        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly bool _priorEncrypted = Globals.IsWalletEncrypted;
        private readonly SecureString _priorPassword = Globals.EncryptPassword;
        private readonly Block _priorLastBlock = Globals.LastBlock;

        public CasterBlockFetchBoundsTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"casterfetch_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
            Globals.IsWalletEncrypted = false;
            Globals.EncryptPassword = new SecureString();
            var me = AccountData.CreateNewAccount(skipSave: true)!;
            me.IsValidating = true;
            AccountData.GetAccounts().Insert(me);
            Globals.LastBlock = new Block { Height = Height - 1 };
        }

        public void Dispose()
        {
            NodeHttp.PeerHandlerForTests = null;
            Globals.LastBlock = _priorLastBlock;
            Globals.IsWalletEncrypted = _priorEncrypted;
            Globals.EncryptPassword = _priorPassword;
            try { DbContext.CloseDB(); } catch { }
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private sealed class Answering : HttpMessageHandler
        {
            private readonly Func<CancellationToken, Task<HttpResponseMessage>> _answer;
            public int Requests;
            public Answering(Func<CancellationToken, Task<HttpResponseMessage>> answer) => _answer = answer;
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
            {
                Interlocked.Increment(ref Requests);
                return _answer(cancel);
            }
        }

        private static readonly Peers Caster = new() { PeerIP = "10.0.0.7", ValidatorAddress = "xCaster" };

        [Fact]
        public async Task ACasterThatNeverAnswers_HoldsTheRoundOnlyUntilItsDeadline()
        {
            var silent = new Answering(async cancel => { await Task.Delay(Timeout.Infinite, cancel); return new HttpResponseMessage(HttpStatusCode.OK); });
            NodeHttp.PeerHandlerForTests = silent;

            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            var watch = Stopwatch.StartNew();
            var block = await CasterBlockFetch.TryFetchBlockAsync(Caster, Height, "xWinner", deadline.Token);
            watch.Stop();

            Assert.Null(block);
            Assert.Equal(1, silent.Requests);
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"took {watch.Elapsed}");
            Assert.True(CasterBlockFetch.RequestTimeout <= TimeSpan.FromSeconds(10));
            Assert.True(CasterBlockFetch.FallbackDeadline <= TimeSpan.FromSeconds(30));
        }

        [Fact]
        public async Task AnAnswerLargerThanAnyBlock_IsNotRead()
        {
            var big = new string('x', NodeHttp.MaxBlockAnswerBytes + 1024);
            var flood = new Answering(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(big, Encoding.UTF8, "application/json") }));
            NodeHttp.PeerHandlerForTests = flood;

            var block = await CasterBlockFetch.TryFetchBlockAsync(Caster, Height, "xWinner");

            Assert.Null(block);
            Assert.Equal(3, flood.Requests); // each attempt refused the answer unread, and the fetch gave up after its three
        }

        [Fact]
        public async Task ABlockAnswer_IsStillTaken()
        {
            var json = Newtonsoft.Json.JsonConvert.SerializeObject(new Block { Height = Height, Validator = "xWinner", Hash = new string('c', 64), Transactions = new System.Collections.Generic.List<Transaction>() });
            NodeHttp.PeerHandlerForTests = new Answering(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") }));

            var block = await CasterBlockFetch.TryFetchBlockAsync(Caster, Height, "xWinner");

            Assert.Equal(Height, block?.Height);
        }
    }
}
