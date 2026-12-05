using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json;
using VerifiedXCore.Controllers;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Nodes;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;
using Step = VerifiedXCore.Services.HeldClaimResolver.Step;
using Answer = VerifiedXCore.Services.HeldClaimResolver.Answer;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Every caster stopped after some of them signed a block and before it was committed: on restart the round picked a new
    /// block, the casters holding the earlier claim refused it, and the height could never be certified (Marigold devnet,
    /// 51,144 for 28 hours and 51,739 for 12 minutes). A caster now keeps the block it signed beside its claim; after a
    /// restart the casters finish a held block that can still gather a certificate, and give up a claim on one that cannot.
    /// No caster signs two blocks at one height.
    /// </summary>
    [Collection("DbContextSequential")]
    public class HeldClaimResolverTests : IDisposable
    {
        private const long Tip = 51_143;
        private const long H = Tip + 1;

        private readonly Block _priorLastBlock = Globals.LastBlock;
        private readonly string _priorAddress = Globals.ValidatorAddress;
        private readonly ConcurrentBag<Peers> _priorCasters = Globals.BlockCasters;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly Func<Peers, long, Task<Answer?>> _priorAsk = HeldClaimResolver.AskPeer;
        private readonly Func<Block, Task<bool>> _priorFinish = HeldClaimResolver.Finish;
        private readonly string _tempRoot;
        private readonly List<string> _casters = Enumerable.Range(1, 5).Select(i => $"xCaster{i}000000000000000000000000000").ToList();
        private readonly Block _tip;
        private readonly List<Block> _finished = new();

        public HeldClaimResolverTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"held_claim_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
            AttestationGuard.ResetForTests();
            Globals.ValidatorAddress = _casters[0];
            Globals.BlockCasters = new ConcurrentBag<Peers>(_casters.Select((c, i) => new Peers { ValidatorAddress = c, PeerIP = $"10.9.0.{i + 1}" }));
            _tip = new Block { Height = Tip, Hash = "tip-51143", PrevHash = "tip-51142", Transactions = new List<Transaction>() };
            Globals.LastBlock = _tip;
            HeldClaimResolver.Finish = b => { _finished.Add(b); return Task.FromResult(true); };
        }

        public void Dispose()
        {
            HeldClaimResolver.AskPeer = _priorAsk;
            HeldClaimResolver.Finish = _priorFinish;
            AttestationGuard.ResetForTests();
            Globals.BlockCasters = _priorCasters;
            Globals.ValidatorAddress = _priorAddress;
            Globals.LastBlock = _priorLastBlock;
            try { DbContext.CloseDB(); } catch { }
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        /// <summary>A block for the next height on our tip, its hash its own.</summary>
        private Block NextBlock(string producer, long timestamp)
        {
            var block = new Block
            {
                Height = H, Version = 4, PrevHash = _tip.Hash, Timestamp = timestamp, Validator = producer, ValidatorAnswer = "a",
                ChainRefId = "test-chain", Transactions = new List<Transaction>(),
            };
            block.MerkleRoot = block.MerkleRootOf();
            block.Hash = block.GetBlockHash();
            return block;
        }

        /// <summary>The other casters answer by address: the hash each signed at the height (null: nothing), with the block when given.</summary>
        private void PeersAnswer(Dictionary<string, Block?> signedBy, ISet<string>? silent = null) =>
            HeldClaimResolver.AskPeer = (peer, height) => Task.FromResult(
                silent?.Contains(peer.ValidatorAddress!) == true ? null
                : new Answer { Height = height, Hash = signedBy.GetValueOrDefault(peer.ValidatorAddress!)?.Hash, Block = signedBy.GetValueOrDefault(peer.ValidatorAddress!) });

        /// <summary>This caster signed <paramref name="block"/> and then restarted: the claim and the block are read back from disk.</summary>
        private static void SignedThenRestarted(Block block)
        {
            Assert.True(AttestationGuard.TryClaim(block));
            AttestationGuard.ForgetMemoryForTests();
        }

        // ── The decision ────────────────────────────────────────────────────────────────────────────

        private static Dictionary<string, Answer?> Answers(params string?[] hashes) =>
            hashes.Select((h, i) => (Key: "c" + i, Value: h == "?" ? null : new Answer { Height = H, Hash = h }))
                .ToDictionary(x => x.Key, x => x.Value);

        [Theory]
        // Four held A, one signed nothing (the incident): A is finished by its holders and by the free caster.
        [InlineData(new[] { "A", "A", "A", "A", null }, "c0", "A", "Resume", "A")]
        [InlineData(new[] { "A", "A", "A", "A", null }, "c4", "A", "Resume", "A")]
        // Two hold A and three are free: the round's new block can win, so the free casters cast as usual.
        [InlineData(new[] { "A", "A", null, null, null }, "c4", "A", "None", null)]
        [InlineData(new[] { "A", "A", null, null, null }, "c0", "A", "Resume", "A")]
        // Split with nobody free: C (one of five) can never win and is given up; A and D (two each) cannot either.
        [InlineData(new[] { "C", "A", "A", "D", "D" }, "c0", "AD", "Release", "C")]
        [InlineData(new[] { "A", "A", "C", "D", "D" }, "c0", "AD", "Release", "A")]
        // A caster that did not answer may have signed anything: it keeps a claim alive.
        [InlineData(new[] { "C", "A", "A", "D", "?" }, "c0", "A", "Release", "C")]
        [InlineData(new[] { "C", "A", "A", "?", "?" }, "c0", "A", "None", null)]
        // A held block nobody kept cannot be finished; while it can still win, its claim is kept.
        [InlineData(new[] { "A", "A", "A", "A", null }, "c0", "", "None", null)]
        public void TheDecision_FinishesABlockThatCanStillWin_AndGivesUpOnlyAClaimThatCannot(string?[] hashes, string self, string withBody, string step, string? hash)
        {
            var decision = HeldClaimResolver.Decide(self, Answers(hashes), required: 3,
                new HashSet<string>(withBody.Select(c => c.ToString()), StringComparer.Ordinal));
            Assert.Equal((Enum.Parse<Step>(step), hash), (decision.Step, decision.Hash));
        }

        // ── The claim store ─────────────────────────────────────────────────────────────────────────

        [Fact]
        public void TheSignedBlock_IsKeptBesideItsClaim_AcrossARestart_AndAClaimIsReleasedOnlyForItsOwnHash()
        {
            var a = NextBlock(_casters[1], 1_000);
            var b = NextBlock(_casters[2], 2_000);
            Assert.True(AttestationGuard.TryClaim(a));
            Assert.False(AttestationGuard.ClaimedBeforeStart(H));                     // made by this process

            AttestationGuard.ForgetMemoryForTests();                                   // a restart
            Assert.True(AttestationGuard.ClaimedBeforeStart(H));
            Assert.Equal(a.Hash, AttestationGuard.SignedBlockAt(H)?.Hash);
            Assert.False(AttestationGuard.TryClaim(b));                                // still one block per height

            Assert.False(AttestationGuard.Release(H, b.Hash));                         // not the claimed hash
            Assert.Equal(a.Hash, AttestationGuard.SignedAt(H));
            Assert.True(AttestationGuard.Release(H, a.Hash));
            Assert.Null(AttestationGuard.SignedBlockAt(H));
            Assert.True(AttestationGuard.TryClaim(b));
        }

        [Fact]
        public void InTheNodesDatabase_TheSignedBlockAndItsTransactions_AreReadBackAfterARestart()
        {
            AttestationGuard.UseDatabaseStoreForTests();
            var a = NextBlock(_casters[1], 1_000);
            a.Transactions = new List<Transaction> { new() { Hash = "tx-1", FromAddress = "xFrom", ToAddress = "xTo", Amount = 1.5M, Fee = 0.1M, Timestamp = 1_000 } };
            Assert.True(AttestationGuard.TryClaim(NextBlockAt(H - 5)));          // an older one: its body goes when a newer is kept
            Assert.True(AttestationGuard.TryClaim(a));

            AttestationGuard.ForgetMemoryForTests();
            var read = AttestationGuard.SignedBlockAt(H);
            Assert.Equal((a.Hash, a.PrevHash, "tx-1", 1.5M), (read?.Hash, read?.PrevHash, read?.Transactions.Single().Hash, read?.Transactions.Single().Amount));
            Assert.Null(AttestationGuard.SignedBlockAt(H - 5));
            Assert.True(AttestationGuard.Release(H, a.Hash));
            AttestationGuard.ForgetMemoryForTests();
            Assert.Null(AttestationGuard.SignedAt(H));
        }

        private Block NextBlockAt(long height)
        {
            var block = NextBlock(_casters[2], 7_000);
            block.Height = height;
            block.Hash = block.GetBlockHash() + height;
            return block;
        }

        // ── The caster after a restart ──────────────────────────────────────────────────────────────

        [Fact]
        public async Task AfterEveryCasterStopped_TheBlockFourOfThemSigned_IsFinished_NotHeldAgainstANewOne()
        {
            var a = NextBlock(_casters[3], 1_000);
            var b = NextBlock(_casters[4], 2_000);                                       // picked after the restart
            SignedThenRestarted(a);
            PeersAnswer(new() { [_casters[1]] = b, [_casters[2]] = a, [_casters[3]] = a, [_casters[4]] = a });

            Assert.True(BlockcasterNode.LooksAtHeldClaims(H));                         // a claim from before the restart
            Assert.True(await HeldClaimResolver.ResolveAsync(H));

            Assert.Equal(a.Hash, Assert.Single(_finished).Hash);
            Assert.Equal(a.Hash, AttestationGuard.SignedAt(H));
        }

        [Fact]
        public async Task TheCasterThatSignedTheNewBlock_HelpsFinishTheHeldOne_OnlyWhenTheNewOneCannotWin()
        {
            var a = NextBlock(_casters[3], 1_000);
            PeersAnswer(new() { [_casters[1]] = a, [_casters[2]] = a, [_casters[3]] = a, [_casters[4]] = a });
            Assert.True(await HeldClaimResolver.ResolveAsync(H));                      // four hold A: help finish it
            Assert.Equal(a.Hash, Assert.Single(_finished).Hash);

            _finished.Clear();
            PeersAnswer(new() { [_casters[1]] = a });                                    // one holds A, four are free
            Assert.False(await HeldClaimResolver.ResolveAsync(H));
            Assert.Empty(_finished);
        }

        [Fact]
        public async Task AClaimOnABlockThatCanNeverGatherACertificate_IsGivenUp_AndTheCasterCanSignTheRoundsBlock()
        {
            var c = NextBlock(_casters[1], 3_000);
            var a = NextBlock(_casters[3], 1_000);
            var d = NextBlock(_casters[4], 4_000);
            SignedThenRestarted(c);
            PeersAnswer(new() { [_casters[1]] = a, [_casters[2]] = a, [_casters[3]] = d, [_casters[4]] = d });

            Assert.True(await HeldClaimResolver.ResolveAsync(H));

            Assert.Empty(_finished);
            Assert.Null(AttestationGuard.SignedAt(H));
            Assert.True(AttestationGuard.TryClaim(NextBlock(_casters[2], 5_000)));
        }

        [Fact]
        public async Task AClaimIsKept_WhileACasterThatDidNotAnswerCouldMakeItWin()
        {
            var c = NextBlock(_casters[1], 3_000);
            var a = NextBlock(_casters[3], 1_000);
            SignedThenRestarted(c);
            PeersAnswer(new() { [_casters[1]] = a, [_casters[2]] = a }, silent: new HashSet<string> { _casters[3], _casters[4] });

            Assert.False(await HeldClaimResolver.ResolveAsync(H));

            Assert.Equal(c.Hash, AttestationGuard.SignedAt(H));
        }

        [Fact]
        public async Task ABlockAPeerServes_IsTakenOnlyWhenItIsTheHashItClaims_OnThisTip()
        {
            var a = NextBlock(_casters[3], 1_000);
            var forged = NextBlock(_casters[3], 9_000);
            HeldClaimResolver.AskPeer = (peer, height) => Task.FromResult<Answer?>(new Answer { Height = height, Hash = a.Hash, Block = forged });

            Assert.False(await HeldClaimResolver.ResolveAsync(H));                     // claims A, serves another block

            Assert.Empty(_finished);
        }

        [Fact]
        public void ACasterLooksAtHeldClaims_AfterARestart_OrFromItsThirdRoundAtAHeight()
        {
            Assert.False(BlockcasterNode.LooksAtHeldClaims(H + 10));
            Assert.False(BlockcasterNode.LooksAtHeldClaims(H + 10));
            Assert.True(BlockcasterNode.LooksAtHeldClaims(H + 10));
        }

        [Fact]
        public void TheRoute_AnswersWithTheBlockThisCasterSigned_OnlyForAHeightNotCommittedHere()
        {
            var a = NextBlock(_casters[3], 1_000);
            Assert.True(AttestationGuard.TryClaim(a));
            var controller = new ValidatorController { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };

            var open = JsonConvert.DeserializeObject<Answer>((string)((OkObjectResult)controller.GetSignedBlock(H).Result!).Value!)!;
            Assert.Equal((a.Hash, a.Hash), (open.Hash, open.Block?.Hash));

            Globals.LastBlock = a;
            var committed = JsonConvert.DeserializeObject<Answer>((string)((OkObjectResult)controller.GetSignedBlock(H).Result!).Value!)!;
            Assert.Null(committed.Hash);
            Assert.Null(committed.Block);
        }
    }
}
