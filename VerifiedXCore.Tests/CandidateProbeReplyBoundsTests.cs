using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Data;
using VerifiedXCore.EllipticCurve;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Nodes;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Every caster checks the round's candidate at about the same time: its version, its height and whether it is ready,
    /// before its block. The casters also exchange winner votes and proof set commitments with each other, and ask each
    /// other for their winning proofs. Each of these answers is read within its deadline and no further than such an
    /// answer can be: a longer one is refused, or counts as no answer, without being read whole.
    /// </summary>
    [Collection("DbContextSequential")]
    public class CandidateProbeReplyBoundsTests : IDisposable
    {
        private const long Tip = 800;
        private const string TipHash = "8a1d0a6e2b9f8e7d6c5b4a39281706f5e4d3c2b1a09f8e7d6c5b4a3928170600";
        private static string Candidate => ServedBlockSigner.Address;
        private const string CandidateIp = "10.9.0.1";
        private const string PeerIp = "10.9.0.2";
        /// <summary>Far more than any answer here may be, so an answer read whole shows.</summary>
        private static long Oversized => Math.Max(24L * 1024 * 1024, 4L * BlockcasterNode.MaxCommitteeExchangeReplyBytes);

        private readonly Block _priorLastBlock = Globals.LastBlock;
        private readonly string _priorAddress = Globals.ValidatorAddress;
        private readonly IHttpClientFactory _priorFactory = Globals.HttpClientFactory;
        private readonly HttpMessageHandler? _priorPeerHandler = NodeHttp.PeerHandlerForTests;
        private readonly ConcurrentBag<Peers> _priorCasters = Globals.BlockCasters;
        private readonly ConcurrentDictionary<string, Proof> _priorProofDict = Globals.CasterProofDict;
        private readonly ConcurrentDictionary<long, ConcurrentDictionary<string, string>> _priorVotes = Globals.CasterWinnerVoteDict;
        private readonly ConcurrentDictionary<long, ConcurrentDictionary<string, ProofSetCommitment>> _priorCommits = Globals.CasterProofSetCommitDict;
        private readonly ConcurrentDictionary<long, ConcurrentDictionary<string, List<string>>> _priorExclusions = Globals.CasterExcludedAddressDict;
        private readonly long _priorSeedHeight = Globals.VrfSeedHeight;
        private readonly bool _priorEncrypted = Globals.IsWalletEncrypted;
        private readonly SecureString _priorPassword = Globals.EncryptPassword;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly string _tempRoot;
        private readonly Peer _peer = new();

        public CandidateProbeReplyBoundsTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"probe_bounds_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
            Globals.IsWalletEncrypted = false;
            Globals.EncryptPassword = new SecureString();
            Globals.VrfSeedHeight = long.MaxValue; // the parent's hash seeds the VRF here
            Globals.ValidatorAddress = "self";
            Globals.LastBlock = new Block { Height = Tip, Hash = TipHash };
            Globals.NetworkValidators.TryRemove(Candidate, out _);
            Globals.CasterProofDict = new ConcurrentDictionary<string, Proof>();
            Globals.CasterWinnerVoteDict = new ConcurrentDictionary<long, ConcurrentDictionary<string, string>>();
            Globals.CasterProofSetCommitDict = new ConcurrentDictionary<long, ConcurrentDictionary<string, ProofSetCommitment>>();
            Globals.CasterExcludedAddressDict = new ConcurrentDictionary<long, ConcurrentDictionary<string, List<string>>>();
            Globals.BlockCasters = new ConcurrentBag<Peers>();
            Globals.BannedIPs ??= new ConcurrentDictionary<string, Peers>();
            NodeHttp.PeerHandlerForTests = null;
            Globals.HttpClientFactory = _peer;
        }

        public void Dispose()
        {
            WinnerVoteStore.PruneBelow(long.MaxValue);
            Globals.NetworkValidators.TryRemove(Candidate, out _);
            NodeHttp.PeerHandlerForTests = _priorPeerHandler;
            Globals.HttpClientFactory = _priorFactory;
            Globals.BlockCasters = _priorCasters;
            Globals.CasterProofDict = _priorProofDict;
            Globals.CasterWinnerVoteDict = _priorVotes;
            Globals.CasterProofSetCommitDict = _priorCommits;
            Globals.CasterExcludedAddressDict = _priorExclusions;
            Globals.VrfSeedHeight = _priorSeedHeight;
            Globals.ValidatorAddress = _priorAddress;
            Globals.LastBlock = _priorLastBlock;
            Globals.IsWalletEncrypted = _priorEncrypted;
            Globals.EncryptPassword = _priorPassword;
            try { DbContext.CloseDB(); } catch { }
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        // ── The candidate's probes ────────────────────────────────────────────────────────────

        private static Block Draft()
        {
            var reward = new Transaction { FromAddress = "Coinbase_BlkRwd", ToAddress = Candidate, TransactionType = TransactionType.TX, Timestamp = 1_000, Amount = 0M };
            reward.Build();
            var b = new Block { Height = Tip + 1, PrevHash = TipHash, Validator = Candidate, Timestamp = 1_000, Version = 4, ChainRefId = "test", Transactions = new List<Transaction> { reward } };
            b.NumOfTx = b.Transactions.Count;
            b.MerkleRoot = b.MerkleRootOf();
            b.Hash = b.GetBlockHash();
            return ServedBlockSigner.Sign(b);
        }

        private static Proof CandidateProof() =>
            new Proof { Address = Candidate, BlockHeight = Tip + 1, PreviousBlockHash = TipHash, ProofHash = "candidate-proof", IPAddress = CandidateIp };

        /// <summary>The candidate as this caster knows it: not seen lately, so its version is asked for.</summary>
        private static NetworkValidator KnownCandidate()
        {
            var nv = new NetworkValidator { Address = Candidate, IPAddress = CandidateIp, IsFullyTrusted = true, LastSeen = 0, CheckFailCount = 0 };
            Globals.NetworkValidators[Candidate] = nv;
            return nv;
        }

        /// <summary>An honest candidate: current version, at the tip, ready, serving its block.</summary>
        private void HonestCandidate()
        {
            var block = JsonConvert.SerializeObject(Draft());
            _peer.Answer = path =>
                path.EndsWith("/GetWalletVersion") ? "99.0.0"
                : path.EndsWith("/GetBlockHeight") ? Tip.ToString()
                : path.EndsWith("/ProducerReady") ? "true"
                : path.Contains("/VerifyBlock/") ? block
                : null;
        }

        /// <summary>The candidate answers <paramref name="route"/> with <paramref name="honest"/> followed by spaces up to <see cref="Oversized"/>.</summary>
        private void Padded(string route, string honest)
        {
            var others = _peer.Answer;
            _peer.Answer = path => path.EndsWith(route) ? Peer.Pad(honest) : others(path);
        }

        private void AssertReadNoFurtherThan(string route, int maxBytes)
        {
            var served = _peer.MostServed(route);
            Assert.True(served > 0, $"{route} was not asked");
            // A reader takes at most the limit and one read more; the whole answer is many times that.
            Assert.True(served <= maxBytes + 128 * 1024, $"{route}: {served} bytes read of a {Oversized}-byte answer (limit {maxBytes})");
        }

        [Fact]
        public async Task AVersionAnswerLongerThanAShortReply_FailsTheCheck_AndIsNotReadWhole()
        {
            var nv = KnownCandidate();
            HonestCandidate();
            // Read whole and trimmed, this is a current version.
            Padded("/GetWalletVersion", "99.0.0");

            var (passed, _) = await ProofUtility.VerifyWinnerAvailability(CandidateProof(), Tip + 1, 10_000);

            Assert.False(passed);
            Assert.Equal(4, nv.CheckFailCount);
            Assert.Equal(0, _peer.Asked("/VerifyBlock/"));
            AssertReadNoFurtherThan("/GetWalletVersion", NodeHttp.MaxPeerReplyBytes);

            // Its version as it is passes, and the check goes on to serve the block.
            nv.CheckFailCount = 0;
            HonestCandidate();
            Assert.True((await ProofUtility.VerifyWinnerAvailability(CandidateProof(), Tip + 1, 10_000)).Item1);
        }

        [Fact]
        public async Task AHeightAnswerLongerThanAShortReply_CountsAsNoHeight_AndIsNotReadWhole()
        {
            HonestCandidate();
            Padded("/GetBlockHeight", Tip.ToString());

            var (height, fromCache) = await ProofUtility.CheckValidatorHeightDetailedAsync(Candidate, CandidateIp, forceRefresh: true);

            Assert.Equal(-1, height);
            Assert.False(fromCache);
            AssertReadNoFurtherThan("/GetBlockHeight", NodeHttp.MaxPeerReplyBytes);

            HonestCandidate();
            Assert.Equal(Tip, (await ProofUtility.CheckValidatorHeightDetailedAsync(Candidate, CandidateIp, forceRefresh: true)).height);
        }

        [Fact]
        public async Task AReadinessAnswerLongerThanAShortReply_CountsAsNoAnswer_AndIsNotReadWhole()
        {
            HonestCandidate();
            // Read whole and trimmed, this says the candidate is not ready.
            Padded("/ProducerReady", "false");

            var (passed, _) = await ProofUtility.VerifyWinnerAvailability(CandidateProof(), Tip + 1, 10_000);

            // As with a node that has no such route, the check goes on to the block, which it serves.
            Assert.True(passed);
            AssertReadNoFurtherThan("/ProducerReady", NodeHttp.MaxPeerReplyBytes);

            // A short "false" is read, and the candidate is skipped.
            HonestCandidate();
            var honest = _peer.Answer;
            _peer.Answer = path => path.EndsWith("/ProducerReady") ? "false" : honest(path);
            Assert.False((await ProofUtility.VerifyWinnerAvailability(CandidateProof(), Tip + 1, 10_000)).Item1);
        }

        [Fact]
        public async Task TheBlockFetchsVersionAnswerLongerThanAShortReply_ServesNoBlock_AndIsNotReadWhole()
        {
            HonestCandidate();
            Padded("/GetWalletVersion", "99.0.0");

            var (served, block) = await ProofUtility.VerifyValAvailability(CandidateIp, Candidate, Tip + 1);

            Assert.False(served);
            Assert.Null(block);
            Assert.Equal(0, _peer.Asked("/VerifyBlock/"));
            AssertReadNoFurtherThan("/GetWalletVersion", NodeHttp.MaxPeerReplyBytes);

            HonestCandidate();
            var (servedNow, blockNow) = await ProofUtility.VerifyValAvailability(CandidateIp, Candidate, Tip + 1);
            Assert.True(servedNow);
            Assert.Equal(Draft().Hash, blockNow!.Hash);
        }

        [Fact]
        public async Task ACandidatesBlockWhoseEntriesReferToAnother_IsNotTakenAsCopiesOfIt()
        {
            // A draft whose root and hash are made over one transaction listed many times, served with every entry after the
            // first only a "$ref" to it: read as copies, it would be the block its hash names.
            const int references = 500;
            var reward = Draft().Transactions[0];
            var draft = Draft();
            draft.Transactions = Enumerable.Repeat(reward, references + 1).ToList();
            draft.NumOfTx = draft.Transactions.Count;
            draft.MerkleRoot = draft.MerkleRootOf();
            draft.Hash = draft.GetBlockHash();
            ServedBlockSigner.Sign(draft);
            var rewardJson = JsonConvert.SerializeObject(reward);
            var listed = "[" + string.Join(",", Enumerable.Repeat(rewardJson, references + 1)) + "]";
            var referencing = "[{\"$id\":\"1\"," + rewardJson.Substring(1) + "," + string.Join(",", Enumerable.Repeat("{\"$ref\":\"1\"}", references)) + "]";
            var served = JsonConvert.SerializeObject(draft).Replace(listed, referencing);
            Assert.Contains("$ref", served);
            HonestCandidate();
            var honest = _peer.Answer;
            _peer.Answer = path => path.Contains("/VerifyBlock/") ? served : honest(path);

            var (taken, block) = await ProofUtility.VerifyValAvailability(CandidateIp, Candidate, Tip + 1);

            Assert.False(taken);
            Assert.Null(block);

            HonestCandidate();
            var (takenNow, blockNow) = await ProofUtility.VerifyValAvailability(CandidateIp, Candidate, Tip + 1);
            Assert.True(takenNow);
            Assert.Equal(Draft().Hash, blockNow!.Hash);
        }

        // ── The casters' exchanges ────────────────────────────────────────────────────────────

        private static (PrivateKey Key, string Pub, string Address) NewKey()
        {
            var key = new PrivateKey("secp256k1");
            var pub = "04" + Convert.ToHexString(key.publicKey().toString()).ToLowerInvariant();
            return (key, pub, AccountData.GetHumanAddress(pub));
        }

        /// <summary>This node's validator account (its own votes and commitments are signed with it), and a committee of it, X (asked at <see cref="PeerIp"/>) and Y (not asked).</summary>
        private ((PrivateKey Key, string Pub, string Address) X, (PrivateKey Key, string Pub, string Address) Y) Committee()
        {
            var self = AccountData.CreateNewAccount(skipSave: true);
            AccountData.GetAccounts().Insert(self);
            Globals.ValidatorAddress = self.Address;
            var x = NewKey();
            var y = NewKey();
            Globals.BlockCasters = new ConcurrentBag<Peers>
            {
                new Peers { ValidatorAddress = self.Address, PeerIP = "" },
                new Peers { ValidatorAddress = x.Address, PeerIP = PeerIp },
                new Peers { ValidatorAddress = y.Address, PeerIP = "" },
            };
            return (x, y);
        }

        private static SignedWinnerVote Vote((PrivateKey Key, string Pub, string Address) voter, long height, string winner)
        {
            var vote = new SignedWinnerVote { BlockHeight = height, VoterAddress = voter.Address, WinnerAddress = winner, Sequence = 1 };
            vote.Signature = SignatureService.CreateSignature(vote.SigningMessage(), voter.Key, voter.Pub);
            return vote;
        }

        [Fact]
        public async Task AWinnerVoteAnswerLongerThanTheCommitteesVotes_IsRefused_AndIsNotReadWhole()
        {
            var (x, y) = Committee();
            const long height = Tip + 1;
            const string winner = "xAgreedWinner";
            var honest = JsonConvert.SerializeObject(new WinnerVoteExchangeResponse { BlockHeight = height, SignedVotes = new() { Vote(x, height, winner), Vote(y, height, winner) } });

            // Read whole, the trailing spaces are nothing to its shape, and both relayed votes made the agreement.
            _peer.Answer = path => path.EndsWith("/ExchangeWinnerVote") ? Peer.Pad(honest) : null;
            Assert.Null(await BlockcasterNode.ReachWinnerAgreementAsync(height, winner));
            AssertReadNoFurtherThan("/ExchangeWinnerVote", BlockcasterNode.MaxCommitteeExchangeReplyBytes);
            Assert.False(Globals.CasterWinnerVoteDict[height].ContainsKey(x.Address));
            Assert.False(Globals.CasterWinnerVoteDict[height].ContainsKey(y.Address));

            // The same answer as it is, at the next height (a second failure at this one could end in the tiebreak): the
            // votes it carries are taken, and they make the agreement.
            const long next = height + 1;
            var honestNext = JsonConvert.SerializeObject(new WinnerVoteExchangeResponse { BlockHeight = next, SignedVotes = new() { Vote(x, next, winner), Vote(y, next, winner) } });
            _peer.Answer = path => path.EndsWith("/ExchangeWinnerVote") ? honestNext : null;
            Assert.Equal(winner, await BlockcasterNode.ReachWinnerAgreementAsync(next, winner));
            Assert.True(Globals.CasterWinnerVoteDict[next].ContainsKey(x.Address));
            Assert.True(Globals.CasterWinnerVoteDict[next].ContainsKey(y.Address));
        }

        private static ProofSetCommitment Commitment((PrivateKey Key, string Pub, string Address) caster, long height, params string[] addresses)
        {
            var sorted = addresses.OrderBy(a => a, StringComparer.Ordinal).ToList();
            var c = new ProofSetCommitment { BlockHeight = height, CasterAddress = caster.Address, ProofAddressesSorted = sorted, CommitmentHash = BlockcasterNode.ComputeProofSetCommitmentHash(sorted), Sequence = 1 };
            c.Signature = SignatureService.CreateSignature(ProofSetCommitmentStore.SigningMessage(c), caster.Key, caster.Pub);
            return c;
        }

        [Fact]
        public async Task AProofSetAnswerLongerThanTheCommitteesCommitments_IsRefused_AndIsNotReadWhole()
        {
            var (x, y) = Committee();
            const long height = Tip + 1;
            var honest = JsonConvert.SerializeObject(new ProofSetExchangeResponse
            {
                BlockHeight = height,
                Commitments = new() { [x.Address] = Commitment(x, height, "xV1", "xV2"), [y.Address] = Commitment(y, height, "xV1", "xV2") },
            });
            var mine = BlockcasterNode.BuildLocalProofSetCommitment(height, new[] { new Proof { Address = "xV1", BlockHeight = height }, new Proof { Address = "xV2", BlockHeight = height } });

            _peer.Answer = path => path.EndsWith("/ExchangeProofSet") ? Peer.Pad(honest) : null;
            Assert.Null(await BlockcasterNode.ReachProofSetAgreementAsync(height, mine));
            AssertReadNoFurtherThan("/ExchangeProofSet", BlockcasterNode.MaxCommitteeExchangeReplyBytes);
            Assert.False(Globals.CasterProofSetCommitDict[height].ContainsKey(x.Address));
            Assert.False(Globals.CasterProofSetCommitDict[height].ContainsKey(y.Address));

            _peer.Answer = path => path.EndsWith("/ExchangeProofSet") ? honest : null;
            Assert.Equal(new List<string> { "xV1", "xV2" }, await BlockcasterNode.ReachProofSetAgreementAsync(height, mine));
        }

        /// <summary>
        /// The cap holds the largest answer an honest caster gives that the answer's shape admits: one commitment a
        /// committee member, each naming one address a validator.
        /// </summary>
        [Fact]
        public void TheExchangeCap_HoldsTheLargestHonestAnswer()
        {
            var address = new string('x', 34);
            var commitments = Enumerable.Range(0, BoundedJson.CommitteeItems).ToDictionary(
                i => address[..^4] + i.ToString("D4"),
                i => new ProofSetCommitment
                {
                    BlockHeight = long.MaxValue, CasterAddress = address, Sequence = long.MaxValue, CommitmentHash = new string('f', 64),
                    Signature = new string('s', 256), ProofAddressesSorted = Enumerable.Repeat(address, BoundedJson.ValidatorItems).ToList(),
                });
            var largest = JsonConvert.SerializeObject(new ProofSetExchangeResponse { BlockHeight = long.MaxValue, Commitments = commitments });

            Assert.Null(BoundedJson.Refusal(largest, BoundedJson.ValidatorApi, typeof(ProofSetExchangeResponse)));
            Assert.True(Encoding.UTF8.GetByteCount(largest) <= BlockcasterNode.MaxCommitteeExchangeReplyBytes,
                $"{Encoding.UTF8.GetByteCount(largest)} > {BlockcasterNode.MaxCommitteeExchangeReplyBytes}");
        }

        [Fact]
        public async Task AWinningProofAnswerLongerThanAShortReply_IsRefused_AndIsNotReadWhole()
        {
            var key = NewKey();
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = key.Address, Balance = ValidatorService.ValidatorRequiredAmount() + 1, Nonce = 0 });
            var (vrf, hash) = ProofUtility.ComputeVrf(key.Pub, Tip + 1, TipHash);
            var theirs = new Proof { Address = key.Address, PublicKey = key.Pub, BlockHeight = Tip + 1, PreviousBlockHash = TipHash, VRFNumber = vrf, ProofHash = hash, IPAddress = PeerIp };
            var honest = JsonConvert.SerializeObject(theirs);
            Globals.BlockCasters = new ConcurrentBag<Peers> { new Peers { ValidatorAddress = key.Address, PeerIP = PeerIp } };
            var mine = new Proof { Address = "self", BlockHeight = Tip + 1, PreviousBlockHash = TipHash };

            _peer.Answer = path => path.Contains("/SendWinningProof/") ? Peer.Pad(honest) : null;
            await BlockcasterNode.GetWinningProof(mine);
            Assert.Empty(Globals.CasterProofDict);
            AssertReadNoFurtherThan("/SendWinningProof/" + (Tip + 1), NodeHttp.MaxPeerReplyBytes);

            _peer.Answer = path => path.Contains("/SendWinningProof/") ? honest : null;
            await BlockcasterNode.GetWinningProof(mine);
            Assert.Equal(key.Address, Globals.CasterProofDict[PeerIp].Address);
        }

        /// <summary>A peer's validator API, answering by request path; an answer is read as it is served, and what is read is counted.</summary>
        private sealed class Peer : IHttpClientFactory
        {
            /// <summary>The answer to a path: text, a <see cref="Body"/>, or null for 404.</summary>
            public Func<string, object?> Answer = _ => null;
            private readonly ConcurrentDictionary<string, long> _mostServed = new();
            private readonly ConcurrentDictionary<string, int> _asked = new();

            public static Body Pad(string honest) => new(Encoding.UTF8.GetBytes(honest), Oversized);

            public int Asked(string route) => _asked.Where(kv => kv.Key.Contains(route)).Sum(kv => kv.Value);
            public long MostServed(string route) => _mostServed.Where(kv => kv.Key.EndsWith(route)).Select(kv => kv.Value).DefaultIfEmpty(0).Max();

            public HttpClient CreateClient(string name) => new(new Handler(this));

            private sealed class Handler : HttpMessageHandler
            {
                private readonly Peer _p;
                public Handler(Peer p) => _p = p;
                protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
                {
                    var path = request.RequestUri!.AbsolutePath;
                    _p._asked.AddOrUpdate(path, 1, (_, n) => n + 1);
                    var answer = _p.Answer(path);
                    HttpContent? content = answer switch
                    {
                        Body body => new StreamContent(body.Counting(served => _p._mostServed.AddOrUpdate(path, served, (_, most) => Math.Max(most, served)))),
                        string text => new StringContent(text),
                        _ => null,
                    };
                    return Task.FromResult(content == null
                        ? new HttpResponseMessage(HttpStatusCode.NotFound)
                        : new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
                }
            }
        }

        /// <summary>An answer's prefix followed by spaces up to its length, made as it is read; its length is not announced.</summary>
        private sealed class Body
        {
            private readonly byte[] _prefix;
            private readonly long _length;
            public Body(byte[] prefix, long length) { _prefix = prefix; _length = length; }
            public Stream Counting(Action<long> onRead) => new Reader(this, onRead);

            private sealed class Reader : Stream
            {
                private readonly Body _b;
                private readonly Action<long> _onRead;
                private long _served;
                public Reader(Body b, Action<long> onRead) { _b = b; _onRead = onRead; }
                public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancel = default)
                {
                    var n = (int)Math.Min(buffer.Length, _b._length - _served);
                    for (var i = 0; i < n; i++)
                    {
                        var at = _served + i;
                        buffer.Span[i] = at < _b._prefix.Length ? _b._prefix[at] : (byte)' ';
                    }
                    _served += n;
                    _onRead(_served);
                    return ValueTask.FromResult(n);
                }
                public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
                public override bool CanRead => true;
                public override bool CanSeek => false;
                public override bool CanWrite => false;
                public override long Length => throw new NotSupportedException();
                public override long Position { get => _served; set => throw new NotSupportedException(); }
                public override void Flush() { }
                public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
                public override void SetLength(long value) => throw new NotSupportedException();
                public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            }
        }
    }
}
