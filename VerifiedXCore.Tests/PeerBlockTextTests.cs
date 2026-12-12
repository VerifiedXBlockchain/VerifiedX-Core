using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Nodes;
using VerifiedXCore.P2P;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A text another node sends as a block is judged before a block is built from it: it holds no more objects and
    /// lists than a block of its length can, at the 30 bytes each takes of a block as the size checks measure it. A text
    /// of entries that are no more than <c>{}</c> builds nothing, wherever it arrives; a block a producer builds, and any
    /// block of the chain's history, is built as before. Each place a block arrives as text is driven with both, and
    /// what it built is read from what it allocated.
    /// </summary>
    [Collection("DbContextSequential")]
    public class PeerBlockTextTests : IDisposable
    {
        private const long Tip = 1_000;
        private const string Chain = "ref";

        private readonly Block _priorLastBlock = Globals.LastBlock;
        private readonly string _priorChainRef = BlockchainData.ChainRef;
        private readonly int _priorMaxBlockSize = Globals.MaxBlockSizeBytes;
        private readonly Func<string, string, Task<string?>> _priorGet = VreeService.HttpGet;

        public PeerBlockTextTests()
        {
            Globals.LastBlock = new Block { Height = Tip };
            BlockchainData.ChainRef = Chain;
            Globals.MaxBlockSizeBytes = 10_485_760;
        }

        public void Dispose()
        {
            VreeService.HttpGet = _priorGet;
            Globals.MaxBlockSizeBytes = _priorMaxBlockSize;
            BlockchainData.ChainRef = _priorChainRef;
            Globals.LastBlock = _priorLastBlock;
        }

        /// <summary>A block's text with 300,000 entries of <c>{}</c> in a list: under a megabyte, and some 70 MB once built.</summary>
        private static string Padded(long height = Tip, string chain = Chain, string list = "MembershipRun") =>
            "{\"Height\":" + height + ",\"ChainRefId\":\"" + chain + "\",\"Hash\":\"h\",\"Transactions\":[],\"" + list + "\":["
            + string.Join(",", Enumerable.Repeat("{}", 300_000)) + "]}";

        /// <summary>A megabyte of transactions, as a producer takes them from its pool, with a certificate.</summary>
        private static Block Full(long height = Tip, string chain = Chain) => new()
        {
            Height = height, ChainRefId = chain, Hash = new string('c', 64), PrevHash = new string('p', 64), Validator = new string('x', 34),
            ValidatorSignature = new string('s', 190), MerkleRoot = new string('m', 64), StateRoot = new string('r', 64),
            Transactions = Enumerable.Range(0, 1_800).Select(i => new Transaction
            {
                Hash = new string('a', 64), FromAddress = new string('x', 34), ToAddress = new string('y', 34), Amount = 1.5M, Fee = 0.00001M,
                Nonce = i, Signature = new string('s', 190), Data = "{\"Function\":\"Transfer()\"}",
            }).ToList(),
            ConsensusCertificate = new ConsensusCertificate
            {
                Attestations = Enumerable.Range(0, 5).Select(i => new CasterAttestation { CasterAddress = new string('x', 34), Signature = new string('s', 190) }).ToList(),
            },
        };

        private static readonly string FullText = JsonConvert.SerializeObject(Full());

        /// <summary>What the calling thread allocated until the handler first waited or returned: where it builds a block, the block.</summary>
        private static long AllocatedBy(Func<Task> handle)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            var handled = handle();
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            handled.GetAwaiter().GetResult();
            return allocated;
        }

        /// <summary>A padded text builds nothing: a few megabytes are read as text, where the built block is some 70 MB.</summary>
        private static void BuildsNothing(Func<string, Task> handle, string padded)
        {
            Assert.True(padded.Length < 1_000_000);
            var allocated = AllocatedBy(() => handle(padded));
            Assert.True(allocated < 16_000_000, $"allocated {allocated} bytes");
        }

        /// <summary>A producer's block is built: its text alone is two bytes a character once decoded.</summary>
        private static void IsBuilt(Func<string, Task> handle, string honest)
        {
            Assert.InRange(honest.Length, 900_000, 1_179_648);
            PeerReplyLimits.BlockTextRefusal(honest); // the room the judging reads the text in is taken once, here
            var allocated = AllocatedBy(() => handle(honest));
            Assert.True(allocated > honest.Length, $"allocated {allocated} bytes for {honest.Length} characters");
        }

        [Fact]
        public void TheJudgement_LeavesRoomForEveryBlockThatPassesTheSizeCheck_AndNoneForEntriesOfNothing()
        {
            Assert.Null(PeerReplyLimits.BlockTextRefusal(null));
            Assert.Null(PeerReplyLimits.BlockTextRefusal("0"));
            Assert.Null(PeerReplyLimits.BlockTextRefusal(FullText));
            // The blocks with the most objects and lists for their length: transactions with nothing in them, and
            // certificate entries with nothing but an empty witness list, each to the largest block there can be.
            var empties = Full();
            empties.Transactions = Enumerable.Range(0, 30_000).Select(_ => new Transaction { Id = LiteDB.ObjectId.Empty }).ToList();
            var witnessed = Full();
            witnessed.ConsensusCertificate!.Attestations = Enumerable.Range(0, 140_000).Select(_ => new CasterAttestation { Proof = new List<AttestationWitness>() }).ToList();
            var records = Full();
            records.MembershipRun = Enumerable.Range(0, 20_000).Select(_ => new CasterMembershipRecord { Signatures = { new RecordSignature() }, Casters = { new CasterInfo() } }).ToList();
            foreach (var block in new[] { empties, witnessed, records })
            {
                var text = JsonConvert.SerializeObject(block);
                Assert.InRange(text.Length, 5_000_000, 10_485_760);
                Assert.Null(PeerReplyLimits.BlockTextRefusal(text));
                Assert.Null(PeerReplyLimits.BlockTextRefusal("[" + text + "," + FullText + "]"));
            }

            foreach (var list in new[] { "MembershipRun", "Transactions", "NotAList" })
                Assert.Contains("objects and lists", PeerReplyLimits.BlockTextRefusal(Padded(list: list)));
            Assert.Contains("objects and lists", PeerReplyLimits.BlockTextRefusal("[" + FullText + "," + Padded() + "]"));
        }

        [Fact]
        public void ABlockPushedByAPeer_IsJudgedBeforeItIsBuilt()
        {
            // Of this node's chain reference, the push is read and nothing more is done with it.
            BuildsNothing(text => NodeDataProcessor.ProcessData("blk", text, "10.0.0.7"), Padded());
            IsBuilt(text => NodeDataProcessor.ProcessData("blk", text, "10.0.0.7"), FullText);
        }

        [Fact]
        public void AConfirmedBlockSentToAValidator_IsJudgedBeforeItIsBuilt()
        {
            // At the tip: a block this node already holds is read and dropped.
            BuildsNothing(text => ValidatorNode.ReceiveConfirmedBlock(text, "10.0.0.7"), Padded());
            IsBuilt(text => ValidatorNode.ReceiveConfirmedBlock(text, "10.0.0.7"), FullText);
        }

        [Fact]
        public void AConfirmedBlockSentToACaster_IsJudgedBeforeItIsBuilt()
        {
            BuildsNothing(text => BlockcasterNode.ReceiveConfirmedBlock(text, "10.0.0.7"), Padded());
            IsBuilt(text => BlockcasterNode.ReceiveConfirmedBlock(text, "10.0.0.7"), FullText);
        }

        [Fact]
        public void ACorrectionBlock_IsJudgedBeforeItIsBuilt()
        {
            // Of another chain reference: the correction is read and refused.
            BuildsNothing(text => ForkCorrectionService.HandleForkCorrectionAsync(Tip, text, "10.0.0.7"), Padded(chain: "other"));
            IsBuilt(text => ForkCorrectionService.HandleForkCorrectionAsync(Tip, text, "10.0.0.7"), JsonConvert.SerializeObject(Full(chain: "other")));
        }

        [Fact]
        public void ABlockServedForAClaim_IsJudgedBeforeItIsBuilt()
        {
            // The request a survey makes for the block behind a peer's claim, answered here in place of the peer.
            var ask = typeof(VreeService).GetMethod("ServedAndCertifiedAsync", BindingFlags.NonPublic | BindingFlags.Static)!;
            Task Claim(string served)
            {
                VreeService.HttpGet = (_, path) => Task.FromResult<string?>(path.StartsWith("GetBlock/") ? served : null);
                return (Task)ask.Invoke(null, new object[] { new NetworkStallSurvey.Reply { Ip = "10.0.0.7", Height = Tip + 1, TipHash = "h" } })!;
            }

            BuildsNothing(Claim, Padded(Tip + 1));
            IsBuilt(Claim, FullText);
        }

        [Fact]
        public void ABlockList_IsJudgedBeforeItIsBuilt()
        {
            // As a peer answers a request for a span of blocks: the list's text, compressed.
            var padded = ("[" + FullText + "," + Padded() + "]").ToCompress();
            Assert.Contains("refused", Assert.Throws<InvalidDataException>(() => P2PClient.DecodeBlockSpan(padded)).Message);

            // The most one answer carries: eight megabytes of blocks.
            var full = "[" + string.Join(",", Enumerable.Range(0, 7).Select(i => JsonConvert.SerializeObject(Full(Tip + i)))) + "]";
            Assert.InRange(full.Length, 7_000_000, BlockServeLimits.MaxListBytes);
            var blocks = P2PClient.DecodeBlockSpan(full.ToCompress());
            Assert.Equal(7, blocks!.Count);
            Assert.All(blocks, block => Assert.Equal(1_800, block.Transactions.Count));
        }

        [Fact]
        public void ARefusedBlockList_IsBannedForWhatItWas()
        {
            // A list whose text is not that of blocks is not called oversized.
            var padded = ("[" + FullText + "," + Padded() + "]").ToCompress();
            var notBlocks = Assert.Throws<InvalidDataException>(() => P2PClient.DecodeBlockSpan(padded));
            Assert.Equal("Block list text is not that of a list of blocks", P2PClient.BlockSpanBanReason(notBlocks));
            var notJson = Assert.Throws<InvalidDataException>(() => P2PClient.DecodeBlockSpan("[{\"Height\":1,}]".ToCompress()));
            Assert.Equal("Block list text is not that of a list of blocks", P2PClient.BlockSpanBanReason(notJson));

            // One that expands past the bound still is.
            using var packed = new MemoryStream();
            using (var gzip = new System.IO.Compression.GZipStream(packed, System.IO.Compression.CompressionLevel.Optimal))
                gzip.Write(new byte[P2PClient.MaxRemoteDecompressedBytes + 1024]);
            var oversized = Assert.Throws<InvalidDataException>(() => P2PClient.DecodeBlockSpan(Convert.ToBase64String(packed.ToArray())));
            Assert.Equal("Oversized compressed block span", P2PClient.BlockSpanBanReason(oversized));
        }
    }
}
