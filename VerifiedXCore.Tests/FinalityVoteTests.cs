using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.AspNetCore.Mvc;
using VerifiedXCore.Controllers;
using VerifiedXCore.Data;
using VerifiedXCore.EllipticCurve;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A seat's finality vote (trust model item 10): one text and one grammar; the two offences (a double vote and a
    /// surround); the record that never lets this node sign either, nor sign where its signing record holds it back; and
    /// the bounded pool of votes received from other seats, through the validator route that takes them.
    /// </summary>
    [Collection("DbContextSequential")]
    public class FinalityVoteTests : IDisposable
    {
        private static readonly string A = new('a', 64), B = new('b', 64), C = new('c', 64);
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly Block _priorLastBlock = Globals.LastBlock;
        private readonly long _priorVote = Globals.FinalityVoteHeight;
        private readonly long _priorEpoch = Globals.FinalityEpochBlocks;
        private readonly Func<string, long, long, bool> _priorIsVoter = FinalityVotePool.IsVoter;
        private readonly PrivateKey _key = new("secp256k1");
        private readonly string _pub;
        private readonly string _me;

        public FinalityVoteTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"fnvote_test_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
            BlockchainData.GetBlocks().InsertSafe(new Block { Height = 0, Hash = "genesis-" + Guid.NewGuid().ToString("N"), Transactions = new List<Transaction>() });
            Globals.FinalityVoteHeight = 1_000;
            Globals.FinalityEpochBlocks = 50;
            Globals.LastBlock = new Block { Height = 1_210 }; // epoch 24
            _pub = "04" + Convert.ToHexString(_key.publicKey().toString()).ToLowerInvariant();
            _me = AccountData.GetHumanAddress(_pub);
            SigningRecord.UseMemoryForTests(true);
            SigningRecord.ResetForTests();
            FinalityVoteRecord.UseMemoryForTests(true);
            FinalityVotePool.ResetForTests();
            FinalityVotePool.IsVoter = (voter, _, _) => voter == _me;
        }

        public void Dispose()
        {
            FinalityVotePool.IsVoter = _priorIsVoter;
            FinalityVotePool.ResetForTests();
            FinalityVoteRecord.UseMemoryForTests(false);
            SigningRecord.UseMemoryForTests(false);
            try { DbContext.CloseDB(); } catch { }
            Globals.LastBlock = _priorLastBlock;
            Globals.FinalityVoteHeight = _priorVote;
            Globals.FinalityEpochBlocks = _priorEpoch;
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private FinalityVote Vote(long source, long target, string targetHash = "", string? voter = null) => new()
        {
            ChainId = ConsensusMessageFormatter.ChainIdAt(FinalityVote.HeightOf(target)), SourceEpoch = source, SourceHash = A,
            TargetEpoch = target, TargetHash = targetHash.Length > 0 ? targetHash : B, TargetCommitment = C, Voter = voter ?? _me,
        };

        [Fact]
        public void TheText_IsOneSpelling_ReadBackExactly()
        {
            const string golden = "VFX_FINALITY_V1|mainnet:abc:0|23|aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa|24|bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb|cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc|xVoter1";
            Assert.True(FinalityVote.TryParse(golden, out var v, out var why), why);
            Assert.Equal(golden, v!.Text);
            Assert.Equal((23L, 24L, "xVoter1", "mainnet:abc:0"), (v.SourceEpoch, v.TargetEpoch, v.Voter, v.ChainId));

            foreach (var bad in new[]
            {
                golden.Replace("VFX_FINALITY_V1", "VFX_FINALITY_V2"),
                golden.Replace("|23|", "|023|"),
                golden.Replace("|23|", "|+23|"),
                golden.Replace("|23|", "|24|"),                       // source not below target
                golden.Replace("|24|", "|22|"),
                golden.Replace("aaaa", "AAAA"),                       // uppercase hex
                golden.Replace("|xVoter1", "|x Voter1"),
                golden + "|extra",
                golden.Substring(0, golden.LastIndexOf('|')),
                golden.Replace("mainnet:abc:0", "main net"),
                golden + new string('x', 600),
            })
                Assert.False(FinalityVote.TryParse(bad, out _, out _), bad);
        }

        [Fact]
        public void TheOffences_AreADoubleVote_AndASurround_OfOneVoter()
        {
            var v = Vote(10, 12);
            Assert.False(FinalityVote.Conflict(v, Vote(10, 12)));                 // the same vote
            Assert.True(FinalityVote.IsDouble(v, Vote(10, 12, C)));               // another target hash
            Assert.True(FinalityVote.IsDouble(v, Vote(11, 12)));                  // another source, same target
            Assert.True(FinalityVote.Conflict(Vote(9, 14), v));                   // surrounds
            Assert.True(FinalityVote.Conflict(v, Vote(9, 14)));                   // either order
            Assert.False(FinalityVote.Conflict(v, Vote(11, 13)));                 // overlap, not a surround
            Assert.False(FinalityVote.Conflict(v, Vote(12, 13)));                 // the next link
            Assert.False(FinalityVote.Conflict(v, Vote(10, 12, C, "xSomeoneElse"))); // another voter
        }

        /// <summary>
        /// After a chain epoch starts at or below a vote's target, the vote this node signed there names a chain the target no
        /// longer has: evidence cannot name it, so it holds nothing back. A vote for the same target under the new chain and
        /// a surround of it are signed, and the stale one is not sent again. An epoch starting above the target leaves the
        /// vote binding: the surround is still refused.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void AVoteUnderAChainEpochItsTargetNoLongerHas_HoldsNothingBack(bool memory)
        {
            var priorEpochs = Globals.ChainEpochList;
            FinalityVoteRecord.UseMemoryForTests(memory);
            try
            {
                Assert.Null(FinalityVoteRecord.TrySign(Vote(21, 23), _key, _pub).Refusal);
                Assert.NotNull(FinalityVoteRecord.BindingSignedFor(23));

                Globals.ChainEpochList = new[] { new ChainEpochs.Entry(FinalityVote.HeightOf(24), 1) };   // above the target
                Assert.Contains("conflict", FinalityVoteRecord.TrySign(Vote(20, 26), _key, _pub).Refusal);

                Globals.ChainEpochList = new[] { new ChainEpochs.Entry(FinalityVote.HeightOf(23), 1) };   // at the target
                Assert.Null(FinalityVoteRecord.BindingSignedFor(23));                       // not sent again
                Assert.Null(FinalityVoteRecord.TrySign(Vote(20, 26), _key, _pub).Refusal);   // surrounds only the stale vote
                Assert.Contains("conflict", FinalityVoteRecord.TrySign(Vote(21, 23, C), _key, _pub).Refusal); // the new one binds
            }
            finally
            {
                Globals.ChainEpochList = priorEpochs;
                FinalityVoteRecord.UseMemoryForTests(true);
            }
        }

        /// <summary>
        /// A vote for the same target under the new chain epoch takes the place of the stale one in the record on disk (one row
        /// per target), and is the one sent again.
        /// </summary>
        [Fact]
        public void AVoteForTheSameTargetUnderANewChainEpoch_TakesTheStaleOnesPlace()
        {
            var priorEpochs = Globals.ChainEpochList;
            FinalityVoteRecord.UseMemoryForTests(false);
            try
            {
                Assert.Null(FinalityVoteRecord.TrySign(Vote(21, 23), _key, _pub).Refusal);
                Globals.ChainEpochList = new[] { new ChainEpochs.Entry(FinalityVote.HeightOf(23), 1) };
                var fresh = Vote(22, 23, C);
                Assert.Null(FinalityVoteRecord.TrySign(fresh, _key, _pub).Refusal);
                Assert.Equal(fresh.Text, FinalityVoteRecord.BindingSignedFor(23)!.Text);
            }
            finally
            {
                Globals.ChainEpochList = priorEpochs;
                FinalityVoteRecord.UseMemoryForTests(true);
            }
        }

        [Fact]
        public void ThisNode_NeverSignsADoubleOrASurround_AndSignsTheSameVoteAgain()
        {
            var (first, refused) = FinalityVoteRecord.TrySign(Vote(20, 22), _key, _pub);
            Assert.Null(refused);
            Assert.True(SignatureService.VerifySignature(_me, Vote(20, 22).Text, first!));
            Assert.NotNull(FinalityVoteRecord.TrySign(Vote(20, 22), _key, _pub).Signature);   // the same vote again
            Assert.Contains("conflict", FinalityVoteRecord.TrySign(Vote(20, 22, C), _key, _pub).Refusal);
            Assert.Contains("conflict", FinalityVoteRecord.TrySign(Vote(19, 23), _key, _pub).Refusal);
            Assert.Contains("conflict", FinalityVoteRecord.TrySign(Vote(21, 22), _key, _pub).Refusal);
            Assert.Null(FinalityVoteRecord.TrySign(Vote(22, 23), _key, _pub).Refusal);
            Assert.Equal(new[] { 22L, 23L }, FinalityVoteRecord.Signed().Select(s => s.Id).OrderBy(x => x));
        }

        [Fact]
        public void ThisNode_SignsNoVote_WhereItsSigningRecordHoldsItBack()
        {
            SigningRecord.Silence(FinalityVote.HeightOf(30), "test");
            Assert.Contains("silenced", FinalityVoteRecord.TrySign(Vote(28, 30), _key, _pub).Refusal);
            Assert.Empty(FinalityVoteRecord.Signed());
            Assert.Null(FinalityVoteRecord.TrySign(Vote(30, 31), _key, _pub).Refusal);
        }

        private FinalityVoteMessage Signed(FinalityVote v) => new() { Text = v.Text, Signature = SignatureService.CreateSignature(v.Text, _key, _pub) };

        [Fact]
        public void TheRoute_HoldsASeatsSignedVote_AndRefusesEverythingElse()
        {
            var controller = new ValidatorController();
            var good = Signed(Vote(22, 24));
            Assert.IsType<OkObjectResult>(controller.FinalityVote(good).Result);
            Assert.Single(FinalityVotePool.ForTarget(24));
            Assert.Equal("known", ((OkObjectResult)controller.FinalityVote(good).Result!).Value);

            Assert.IsType<BadRequestObjectResult>(controller.FinalityVote(new FinalityVoteMessage { Text = Vote(21, 24).Text, Signature = Signed(Vote(22, 25)).Signature }).Result);
            Assert.IsType<BadRequestObjectResult>(controller.FinalityVote(Signed(Vote(22, 24, voter: "xNotASeat"))).Result);
            Assert.IsType<BadRequestObjectResult>(controller.FinalityVote(Signed(Vote(5, 10))).Result);       // older than the epochs kept
            Assert.IsType<BadRequestObjectResult>(controller.FinalityVote(Signed(Vote(22, 26))).Result);      // more than one ahead
            Assert.IsType<BadRequestObjectResult>(controller.FinalityVote(Signed(new FinalityVote
            {
                ChainId = "mainnet:another:0", SourceEpoch = 22, SourceHash = A, TargetEpoch = 24, TargetHash = B, TargetCommitment = C, Voter = _me,
            })).Result);
            Assert.IsType<BadRequestResult>(controller.FinalityVote(null).Result);
        }

        [Fact]
        public void ThePool_HoldsAtMostTwoTextsPerVoterAndTarget_TheSecondIsEvidence()
        {
            Assert.Null(FinalityVotePool.Receive(Signed(Vote(22, 24)).Text, Signed(Vote(22, 24)).Signature));
            Assert.Null(FinalityVotePool.Receive(Signed(Vote(23, 24)).Text, Signed(Vote(23, 24)).Signature));
            Assert.Contains("two votes", FinalityVotePool.Receive(Signed(Vote(21, 24)).Text, Signed(Vote(21, 24)).Signature));
            Assert.Equal(2, FinalityVotePool.Held(_me, 24).Count);
            Assert.Single(FinalityVotePool.ForTarget(24)); // one counted vote per voter

            Globals.LastBlock = new Block { Height = 999 };
            Assert.Contains("not taken", FinalityVotePool.Receive(Signed(Vote(18, 19)).Text, Signed(Vote(18, 19)).Signature));
        }

        [Fact]
        public void ARefusedVote_LeavesNothingInThePool()
        {
            var v = Vote(22, 24);
            Assert.NotNull(FinalityVotePool.Receive(v.Text, ""));
            Assert.NotNull(FinalityVotePool.Receive(v.Text, Signed(Vote(22, 25)).Signature));
            Assert.Empty(FinalityVotePool.Held(_me, 24));
            Assert.Equal(0, FinalityVotePool.KeysForTests);
        }

        [Fact]
        public void SigningTheSameVoteAgain_FlushesTheRecordFirst()
        {
            FinalityVoteRecord.UseMemoryForTests(false);
            SigningRecord.DurableForTests = () => true;
            try
            {
                Assert.NotNull(FinalityVoteRecord.TrySign(Vote(20, 22), _key, _pub).Signature);
                SigningRecord.DurableForTests = () => false;
                Assert.Contains("flushed", FinalityVoteRecord.TrySign(Vote(20, 22), _key, _pub).Refusal);
            }
            finally { SigningRecord.DurableForTests = null; FinalityVoteRecord.UseMemoryForTests(true); }
        }

        [Fact]
        public void ThePool_DropsVotesOlderThanTheEpochsKept_OnceTheEpochMovesOn()
        {
            Assert.Null(FinalityVotePool.Receive(Signed(Vote(17, 18)).Text, Signed(Vote(17, 18)).Signature)); // epoch 24 now: 18 is kept
            Globals.LastBlock = new Block { Height = 1_260 };                                                   // epoch 25: 18 is not
            Assert.Null(FinalityVotePool.Receive(Signed(Vote(23, 25)).Text, Signed(Vote(23, 25)).Signature));
            Assert.Empty(FinalityVotePool.ForTarget(18));
            Assert.Single(FinalityVotePool.ForTarget(25));
        }
    }
}
