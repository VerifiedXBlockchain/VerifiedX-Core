using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Linq;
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
    /// block, holds the round neither for minutes nor in memory. Its answer is judged as text before a block is built
    /// from it: one that lists more than a block does is no block, however few bytes it is.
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
            Globals.LastBlock = new Block { Height = Height - 1, Hash = new string('p', 64) };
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

        private sealed class Answering : HttpMessageHandler, IHttpClientFactory
        {
            private readonly Func<CancellationToken, Task<HttpResponseMessage>> _answer;
            public int Requests;
            public HttpClient CreateClient(string name) => new HttpClient(this, disposeHandler: false);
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
        public async Task ACasterThatNeverAnswers_SpendsOnlyItsShare_AndTheNextCasterIsStillAsked()
        {
            var json = Newtonsoft.Json.JsonConvert.SerializeObject(ServedBlockSigner.Sign(new Block { Height = Height, PrevHash = new string('p', 64), Hash = new string('c', 64), Transactions = new System.Collections.Generic.List<Transaction>() }));
            var asked = new System.Collections.Concurrent.ConcurrentBag<string>();
            NodeHttp.PeerHandlerForTests = new ByHost(asked, json);

            using var round = new CancellationTokenSource(CasterBlockFetch.FallbackDeadline);
            var watch = Stopwatch.StartNew();
            Block? block = null;
            foreach (var caster in new[] { new Peers { PeerIP = "10.0.0.8" }, new Peers { PeerIP = "10.0.0.9" } })
            {
                using var share = CasterBlockFetch.ShareOf(round.Token, 6); // a share of five seconds each
                block = await CasterBlockFetch.TryFetchBlockAsync(caster, Height, "xWinner", share.Token);
                if (block != null) break;
            }
            watch.Stop();

            Assert.Equal(Height, block?.Height);
            Assert.Contains("10.0.0.9", asked);
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(15), $"took {watch.Elapsed}");
        }

        /// <summary>10.0.0.8 takes the request and never answers; any other host answers with the block.</summary>
        private sealed class ByHost : HttpMessageHandler
        {
            private readonly System.Collections.Concurrent.ConcurrentBag<string> _asked;
            private readonly string _block;
            public ByHost(System.Collections.Concurrent.ConcurrentBag<string> asked, string block) { _asked = asked; _block = block; }
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
            {
                _asked.Add(request.RequestUri!.Host);
                if (request.RequestUri.Host == "10.0.0.8") await Task.Delay(Timeout.Infinite, cancel);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(_block, Encoding.UTF8, "application/json") };
            }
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

        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        public async Task ForkRecovery_UsesTheBlockReplyLimit(int extraBytes)
        {
            var prior = (Globals.HttpClientFactory, Globals.Nodes, Globals.MaxBlockSizeBytes, NodeHttp.PeerHandlerForTests);
            try
            {
                Globals.Nodes = new();
                Globals.MaxBlockSizeBytes = 1024;
                var json = Newtonsoft.Json.JsonConvert.SerializeObject(new Block { Height = Height, Hash = new string('c', 64), Transactions = new System.Collections.Generic.List<Transaction>() });
                var body = json.PadRight(NodeHttp.MaxBlockAnswerBytes + extraBytes);
                Assert.Equal(NodeHttp.MaxBlockAnswerBytes + extraBytes, Encoding.UTF8.GetByteCount(body));
                var reply = new Answering(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    { Content = new StringContent(body, Encoding.UTF8, "application/json") }));
                Globals.HttpClientFactory = reply;
                NodeHttp.PeerHandlerForTests = null;

                var block = await ForkRecoveryUtility.FetchCommittedBlockAsync(Caster.PeerIP, Height);

                Assert.Equal(1, reply.Requests);
                if (extraBytes == 0) Assert.Equal(Height, block?.Height);
                else Assert.Null(block);
            }
            finally { (Globals.HttpClientFactory, Globals.Nodes, Globals.MaxBlockSizeBytes, NodeHttp.PeerHandlerForTests) = prior; }
        }

        /// <summary>A block for a repair within the length limit that lists more transactions than any block holds: dropped as text, before a block is built from it.</summary>
        [Theory]
        [InlineData(0, true)]
        [InlineData(1, false)]
        public async Task ForkRecovery_BuildsNoBlockFromAListLongerThanAnyBlocks(int over, bool taken)
        {
            var prior = (Globals.HttpClientFactory, Globals.Nodes, NodeHttp.PeerHandlerForTests);
            try
            {
                Globals.Nodes = new();
                var body = $"{{\"Height\":{Height},\"Hash\":\"{new string('c', 64)}\",\"Transactions\":[{string.Join(",", System.Linq.Enumerable.Repeat("{}", BoundedJson.BlockTransactionItems + over))}]}}";
                Assert.True(body.Length < NodeHttp.MaxBlockAnswerBytes);
                var reply = new Answering(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") }));
                (Globals.HttpClientFactory, NodeHttp.PeerHandlerForTests) = (reply, null);

                var block = await ForkRecoveryUtility.FetchCommittedBlockAsync(Caster.PeerIP, Height);

                Assert.Equal(1, reply.Requests);
                Assert.Equal(taken, block != null);
            }
            finally { (Globals.HttpClientFactory, Globals.Nodes, NodeHttp.PeerHandlerForTests) = prior; }
        }

        /// <summary>A node's height and its health are short answers: a peer that keeps sending is read no further than one.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task APeersHeightAndHealth_AreReadNoFurtherThanAShortAnswer(bool health)
        {
            var prior = (Globals.HttpClientFactory, NodeHttp.PeerHandlerForTests);
            try
            {
                async Task<long?> Ask()
                {
                    if (health) return (await NetworkStallSurvey.CollectAsync(new[] { new NetworkStallSurvey.Node { Ip = Caster.PeerIP } })).Single().Height;
                    var asked = typeof(ForkDetectionService).GetMethod("GetPeerTipHeightAsync", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
                    return await (Task<long?>)asked.Invoke(null, new object[] { Caster.PeerIP })!;
                }
                var honest = health ? "{\"Height\":41,\"TipHash\":\"aa\"}" : "\"41\"";
                Answers(() => new System.IO.MemoryStream(Encoding.UTF8.GetBytes(honest)));
                Assert.Equal(41, await Ask());

                Counting? sent = null;
                Answers(() => sent = new Counting(Encoding.UTF8.GetBytes(honest.PadRight(8 * 1024 * 1024))));
                Assert.NotEqual(41, await Ask());
                Assert.InRange(sent!.Read, 1, 512 * 1024);
            }
            finally { (Globals.HttpClientFactory, NodeHttp.PeerHandlerForTests) = prior; }

            void Answers(System.Func<System.IO.Stream> body)
            {
                var peer = new Answering(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(body()) }));
                (Globals.HttpClientFactory, NodeHttp.PeerHandlerForTests) = (peer, null);
            }
        }

        private sealed class Counting : System.IO.MemoryStream
        {
            public new long Read;
            public Counting(byte[] bytes) : base(bytes) { }
            public override bool CanSeek => false; // so the answer names no length
            public override async Task CopyToAsync(System.IO.Stream to, int size, CancellationToken cancel) { Read = Length; await base.CopyToAsync(to, size, cancel); }
            public override async ValueTask<int> ReadAsync(System.Memory<byte> buffer, CancellationToken cancel = default)
            {
                var n = await base.ReadAsync(buffer, cancel);
                Read += n;
                return n;
            }
        }

        [Fact]
        public async Task ABlockAnswer_IsStillTaken()
        {
            var json = Newtonsoft.Json.JsonConvert.SerializeObject(ServedBlockSigner.Sign(new Block { Height = Height, PrevHash = new string('p', 64), Hash = new string('c', 64), Transactions = new System.Collections.Generic.List<Transaction>() }));
            NodeHttp.PeerHandlerForTests = new Answering(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") }));

            var block = await CasterBlockFetch.TryFetchBlockAsync(Caster, Height, "xWinner");

            Assert.Equal(Height, block?.Height);
        }

        /// <summary>
        /// A copy a caster passes on that this node's validation refuses before it reads a transaction is not taken from that
        /// caster: its producer's signature is outside the block hash, so the copy can have lost it on the way, and another
        /// caster may hold the block as it was signed.
        /// </summary>
        [Theory]
        [InlineData(false, "no-signature")]
        [InlineData(false, "anothers-signature")]
        [InlineData(false, "another-count")]
        [InlineData(false, "another-predecessor")]
        [InlineData(false, "stamped-ahead")]
        [InlineData(true, "no-signature")]
        [InlineData(true, "anothers-signature")]
        [InlineData(true, "another-count")]
        [InlineData(true, "another-predecessor")]
        [InlineData(true, "stamped-ahead")]
        [InlineData(false, "another-height")]
        [InlineData(true, "another-height")]
        public async Task ACopyThisNodeRefusesBeforeItsTransactions_IsNotTakenFromACaster(bool restarting, string fault)
        {
            var copy = ServedBlockSigner.Sign(new Block { Height = Height, PrevHash = Globals.LastBlock.Hash, Hash = new string('c', 64), Transactions = new System.Collections.Generic.List<Transaction>() });
            switch (fault)
            {
                case "no-signature": copy.ValidatorSignature = null!; break;
                case "anothers-signature": copy.Validator = AccountData.GetLocalValidator()!.Address; break; // signed by a key that is not the named producer's
                case "another-count": copy.NumOfTx = 1; break;
                case "another-predecessor": copy.PrevHash = new string('q', 64); break;
                case "stamped-ahead": copy.Timestamp = TimeUtil.GetTime() + 86_400; break;
                case "another-height": copy.Height = Height + 1; break;
            }
            var serving = Serving(Newtonsoft.Json.JsonConvert.SerializeObject(copy));

            Assert.Null(await Fetch(restarting));
            Assert.Equal(1, serving.Requests); // and that caster is not asked for it again

            // The block as its producer signed it is taken.
            Serving(Newtonsoft.Json.JsonConvert.SerializeObject(ServedBlockSigner.Sign(new Block { Height = Height, PrevHash = Globals.LastBlock.Hash, Hash = new string('c', 64), Transactions = new System.Collections.Generic.List<Transaction>() })));
            Assert.Equal(Height, (await Fetch(restarting))?.Height);
        }

        /// <summary>
        /// A copy from a caster keeps an election record only when the record is valid for the block here and the block's
        /// certificate holds under it: the record is outside the block's hash, so the copy is the same block with or without
        /// it, and it is taken without it.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ACopyWithARecordAndNoCertificateThatHoldsUnderIt_IsTakenFromACasterWithoutIt(bool restarting)
        {
            var copy = ServedBlockSigner.Sign(new Block { Height = Height, PrevHash = Globals.LastBlock.Hash, Hash = new string('c', 64), Transactions = new System.Collections.Generic.List<Transaction>() });
            copy.MembershipRecord = new CasterMembershipRecord();
            Serving(Newtonsoft.Json.JsonConvert.SerializeObject(copy));

            var block = await Fetch(restarting);

            Assert.Equal(Height, block?.Height);
            Assert.Null(block!.MembershipRecord);
        }

        /// <summary>A block of the round's height by its winner, as a caster serves it, with <paramref name="entries"/> entries of <c>{}</c> in a list.</summary>
        private static string Padded(string list, int entries) =>
            "{\"Height\":" + Height + ",\"Validator\":\"xWinner\",\"Hash\":\"" + new string('c', 64) + "\",\"" + list + "\":["
            + string.Join(",", Enumerable.Repeat("{}", entries)) + "]}";

        /// <summary>
        /// The fetch as a round makes it, or as a seed caster makes it while the chain is restarted (a mode no test can
        /// put the node in, so that request is called as the fetch calls it).
        /// </summary>
        private static Task<Block?> Fetch(bool restarting) => !restarting
            ? CasterBlockFetch.TryFetchBlockAsync(Caster, Height, "xWinner")
            : (Task<Block?>)typeof(CasterBlockFetch).GetMethod("GetBlockLegacyAsync", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
                .Invoke(null, new object[] { "http://10.0.0.7/valapi/validator/", Height, CancellationToken.None })!;

        private static Answering Serving(string body)
        {
            var serving = new Answering(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") }));
            NodeHttp.PeerHandlerForTests = serving;
            return serving;
        }

        [Theory]
        [InlineData(false, "Transactions")]
        [InlineData(false, "MembershipRun")]
        [InlineData(true, "Transactions")]
        [InlineData(true, "MembershipRun")]
        public async Task AnAnswerListingMoreThanABlockHolds_IsNoBlock_AndIsNotAskedForAgain(bool restarting, string list)
        {
            // Three bytes an entry: a few hundred kilobytes of answer, far within what is read of one.
            var body = Padded(list, 100_000);
            Assert.True(body.Length < NodeHttp.MaxBlockAnswerBytes / 10);
            var serving = Serving(body);

            var block = await Fetch(restarting);

            Assert.Null(block);
            Assert.Equal(1, serving.Requests);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ABlockOfAsManyTransactionsAsABlockCarries_IsStillTaken(bool restarting)
        {
            var full = new Block
            {
                Height = Height, Validator = "xWinner", Hash = new string('c', 64), ChainRefId = "ref",
                Transactions = Enumerable.Range(0, Globals.MaxTransactionsPerBlock).Select(i => new Transaction
                {
                    Id = LiteDB.ObjectId.NewObjectId(), Hash = new string('a', 64), FromAddress = new string('x', 34), ToAddress = new string('y', 34),
                    Amount = 1.5M, Nonce = i, Signature = new string('s', 190), Data = "{\"Function\":\"Transfer()\"}",
                }).ToList(),
                ConsensusCertificate = new ConsensusCertificate
                {
                    Attestations = Enumerable.Range(0, 5).Select(i => new CasterAttestation { CasterAddress = "xCaster" + i, Signature = new string('s', 190) }).ToList(),
                },
            };
            // One transaction of the largest size a vault transaction may be, among them.
            full.Transactions[1].Data = new string('d', Globals.MaxVbtcVaultTxSizeBytes);
            full.PrevHash = Globals.LastBlock.Hash;
            Serving(Newtonsoft.Json.JsonConvert.SerializeObject(ServedBlockSigner.Sign(full)));

            var block = await Fetch(restarting);

            Assert.Equal(Globals.MaxTransactionsPerBlock, block?.Transactions.Count);
            Assert.Equal(5, block?.ConsensusCertificate?.Attestations.Count);
        }

        /// <summary>
        /// A block of the round's height by its winner whose first transaction carries <paramref name="dataChars"/> of Data and
        /// names itself with "$id", followed by <paramref name="references"/> entries that are no more than a "$ref" to it.
        /// </summary>
        private static string Referencing(int dataChars, int references)
        {
            var transaction = new Transaction { Hash = new string('a', 64), FromAddress = new string('x', 34), ToAddress = new string('y', 34), Amount = 1M, Data = new string('d', dataChars) };
            var transactionJson = Newtonsoft.Json.JsonConvert.SerializeObject(transaction);
            var signed = ServedBlockSigner.Sign(new Block { Height = Height, PrevHash = Globals.LastBlock.Hash, Hash = new string('c', 64), Transactions = new System.Collections.Generic.List<Transaction> { transaction } });
            signed.NumOfTx = references + 1; // the count of the entries as they are served
            var block = Newtonsoft.Json.JsonConvert.SerializeObject(signed);
            var referencing = "[{\"$id\":\"1\"," + transactionJson.Substring(1) + "," + string.Join(",", Enumerable.Repeat("{\"$ref\":\"1\"}", references)) + "]";
            var body = block.Replace("[" + transactionJson + "]", referencing);
            Assert.NotEqual(block, body);
            return body;
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AnAnswerWhoseEntriesReferToAnother_IsNotBuiltIntoCopiesOfIt(bool restarting)
        {
            const int references = 2_000;
            var body = Referencing(20_000, references);
            void CheckEntries(Block block)
            {
                Assert.Equal(references + 1, block.Transactions.Count);
                Assert.Equal(20_000, block.Transactions[0].Data!.Length);
                Assert.DoesNotContain(block.Transactions.Skip(1), t => ReferenceEquals(t, block.Transactions[0]));
                Assert.All(block.Transactions.Skip(1), t => Assert.Null(t.Data));
                var servedOn = Newtonsoft.Json.JsonConvert.SerializeObject(block);
                Assert.True(servedOn.Length <= body.Length + references * 512L, $"{servedOn.Length} chars served on from a {body.Length}-char answer");
            }

            // A reference is an ordinary member. The other entries have no Amount or Fee.
            // Their default zero is written as 0.0, so the next caster would read a different copy.
            Assert.Null(ProofUtility.ServedBlockRefusal(body));
            var read = Newtonsoft.Json.JsonConvert.DeserializeObject<Block>(body, JsonSecurityHelper.PeerObjectSettings)!;
            CheckEntries(read);
            Assert.False(HeldClaimResolver.CanBeOffered(read));
            var serving = Serving(body);
            Assert.Null(await Fetch(restarting));
            Assert.Equal(1, serving.Requests);

            // The same entries with the amounts as the next caster reads them can be offered again.
            Serving(body.Replace("{\"$ref\":\"1\"}", "{\"$ref\":\"1\",\"Amount\":0.0,\"Fee\":0.0}"));
            var block = await Fetch(restarting);
            Assert.NotNull(block);
            CheckEntries(block!);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ABlockAnswer_IsTakenAsItWasServed(bool restarting)
        {
            var served = new Block
            {
                Height = Height, Validator = "xWinner", Hash = new string('c', 64), ChainRefId = "ref", PrevHash = new string('p', 64),
                Transactions = Enumerable.Range(0, 3).Select(i => new Transaction
                {
                    Hash = new string('a', 64), FromAddress = new string('x', 34), ToAddress = new string('y', 34),
                    Amount = 0.00001M, Nonce = i, Signature = new string('s', 190),
                    // Data is text: names in it that a reader could take for its own are left as they are.
                    Data = "{\"$id\":\"1\",\"$ref\":\"1\",\"$type\":\"System.Object\",\"Function\":\"Transfer()\"}",
                }).ToList(),
                ConsensusCertificate = new ConsensusCertificate
                {
                    Attestations = Enumerable.Range(0, 3).Select(i => new CasterAttestation { CasterAddress = "xCaster" + i, Signature = new string('s', 190) }).ToList(),
                },
            };
            BlockStaging.TrimCertificate(served);
            var json = Newtonsoft.Json.JsonConvert.SerializeObject(ServedBlockSigner.Sign(served));
            Serving(json);

            var block = await Fetch(restarting);

            Assert.NotNull(block);
            Assert.Equal(json, Newtonsoft.Json.JsonConvert.SerializeObject(block));
            Assert.Equal(served.GetBlockHash(), block!.GetBlockHash());
        }
    }
}
