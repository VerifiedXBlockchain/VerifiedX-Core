using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json;
using VerifiedXCore.Controllers;
using VerifiedXCore.Data;
using VerifiedXCore.EllipticCurve;
using VerifiedXCore.Extensions;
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
    /// 51,144 for 28 hours and 51,739 for 12 minutes). A caster now keeps the block it signed beside its claim, and after a
    /// restart the casters finish a held block that can still gather a certificate, through the round's own certificate
    /// collector. An answer counts only with its caster's signature over the block it names. No claim is given up, and no
    /// caster signs two blocks at one height.
    /// </summary>
    [Collection("DbContextSequential")]
    public class HeldClaimResolverTests : IDisposable
    {
        private const long Tip = 51_143;
        private const long H = Tip + 1;

        private readonly Block _priorLastBlock = Globals.LastBlock;
        private readonly string _priorAddress = Globals.ValidatorAddress;
        private readonly ConcurrentBag<Peers> _priorCasters = Globals.BlockCasters;
        private readonly IHttpClientFactory _priorFactory = Globals.HttpClientFactory;
        private readonly bool _priorIsCaster = Globals.IsBlockCaster;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly Func<Peers, long, Task<Answer?>> _priorAsk = HeldClaimResolver.AskPeer;
        private readonly Func<Block, Task> _priorCommit = HeldClaimResolver.Commit;
        private readonly Func<Block, Task<bool>> _priorTakes = ConsensusCertificateHelper.TakesAtTip;
        private readonly string _tempRoot;
        private readonly List<(PrivateKey Key, string Pub, string Address, string Ip)> _casters = new();
        private readonly Block _tip;
        private readonly List<Block> _committed = new();
        /// <summary>What each caster has signed at the height, as its GetAttestations route serves it.</summary>
        private readonly Dictionary<string, List<CasterAttestation>> _storedByIp = new();

        public HeldClaimResolverTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"held_claim_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
            AttestationGuard.ResetForTests();
            for (var i = 0; i < 5; i++)
            {
                var key = new PrivateKey("secp256k1");
                var pub = "04" + Convert.ToHexString(key.publicKey().toString()).ToLowerInvariant();
                _casters.Add((key, pub, AccountData.GetHumanAddress(pub), $"10.9.0.{i + 1}"));
            }
            var self = _casters[0];
            AccountData.GetAccounts().InsertSafe(new Account { Address = self.Address, PublicKey = self.Pub, PrivateKey = self.Key.secret.ToString("x"), IsValidating = true });
            Globals.ValidatorAddress = self.Address;
            Globals.IsBlockCaster = true;
            Globals.BlockCasters = new ConcurrentBag<Peers>(_casters.Select(c => new Peers { ValidatorAddress = c.Address, PeerIP = c.Ip }));
            _tip = new Block { Height = Tip, Hash = "tip-51143", PrevHash = "tip-51142", Transactions = new List<Transaction>() };
            Globals.LastBlock = _tip;
            Globals.HttpClientFactory = new CasterRoutes(_storedByIp);
            ConsensusCertificateHelper.TakesAtTip = _ => Task.FromResult(true);
            HeldClaimResolver.Commit = b => { _committed.Add(b); return Task.CompletedTask; };
        }

        public void Dispose()
        {
            HeldClaimResolver.AskPeer = _priorAsk;
            HeldClaimResolver.Commit = _priorCommit;
            ConsensusCertificateHelper.TakesAtTip = _priorTakes;
            AttestationGuard.ResetForTests();
            Globals.HttpClientFactory = _priorFactory;
            Globals.IsBlockCaster = _priorIsCaster;
            Globals.BlockCasters = _priorCasters;
            Globals.ValidatorAddress = _priorAddress;
            Globals.LastBlock = _priorLastBlock;
            try { DbContext.CloseDB(); } catch { }
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        /// <summary>A block for the next height on our tip, its hash its own.</summary>
        private Block NextBlock(int producer, long timestamp)
        {
            var block = new Block
            {
                Height = H, Version = 4, PrevHash = _tip.Hash, Timestamp = timestamp, Validator = _casters[producer].Address, ValidatorAnswer = "a",
                ChainRefId = "test-chain", Transactions = new List<Transaction>(),
            };
            block.MerkleRoot = block.MerkleRootOf();
            block.Hash = block.GetBlockHash();
            return block;
        }

        private static string Message(Block b) => ConsensusMessageFormatter.FormatAttestationV1(b.Height, b.Hash, b.Validator, b.PrevHash);

        private string SignedBy(int caster, Block b) => SignatureService.CreateSignature(Message(b), _casters[caster].Key, _casters[caster].Pub);

        /// <summary>Caster <paramref name="i"/>'s answer that it signed <paramref name="block"/>, signed by it (or by another key).</summary>
        private Answer Holding(int i, Block block, int? forgedBy = null) =>
            new() { Height = H, Hash = block.Hash, Block = block, Signature = SignedBy(forgedBy ?? i, block) };

        private void PeersAnswer(Dictionary<int, Answer?> byCaster)
        {
            HeldClaimResolver.AskPeer = (peer, height) =>
            {
                var i = _casters.FindIndex(c => c.Address == peer.ValidatorAddress);
                return Task.FromResult(byCaster.TryGetValue(i, out var a) ? a : new Answer { Height = height });
            };
        }

        /// <summary>The holders of <paramref name="block"/> sign it again as they resume, and their routes serve the signature.</summary>
        private void HoldersSignAgain(Block block, params int[] holders)
        {
            foreach (var i in holders)
                _storedByIp[_casters[i].Ip] = new List<CasterAttestation> { new() { CasterAddress = _casters[i].Address, Signature = SignedBy(i, block) } };
        }

        /// <summary>This caster signed <paramref name="block"/> and then restarted: the claim and the block are read back from disk.</summary>
        private static void SignedThenRestarted(Block block)
        {
            Assert.True(AttestationGuard.TryClaim(block));
            AttestationGuard.ForgetMemoryForTests();
        }

        // ── The decision ────────────────────────────────────────────────────────────────────────────

        [Theory]
        // Four hold A, one signed nothing (the incident): A is finished by its holders and by the free caster.
        [InlineData("A,A,A,A,-", 0, "c0", "A", "Resume", "A")]
        [InlineData("A,A,A,A,-", 0, "c4", "A", "Resume", "A")]
        // Two hold A and three are free: the round's new block can still win, so the free casters cast as usual.
        [InlineData("A,A,-,-,-", 0, "c4", "A", "None", null)]
        [InlineData("A,A,-,-,-", 0, "c0", "A", "Resume", "A")]
        // A caster holding another block never signs A.
        [InlineData("A,A,A,B,-", 0, "c3", "AB", "None", null)]
        // Members that did not answer, or did not prove what they signed, may have signed anything.
        [InlineData("A,A,-", 2, "c2", "A", "None", null)]
        // A held block nobody kept cannot be finished.
        [InlineData("A,A,A,A,-", 0, "c0", "", "None", null)]
        public void TheDecision_FinishesAHeldBlockThatCanStillWin(string signed, int unknown, string self, string withBody, string step, string? hash)
        {
            var claims = signed.Split(',').Select((h, i) => ("c" + i, h == "-" ? "" : h)).ToDictionary(x => x.Item1, x => (string?)x.Item2);
            var decision = HeldClaimResolver.Decide(self, claims, unknown, required: 3, new HashSet<string>(withBody.Select(c => c.ToString()), StringComparer.Ordinal));
            Assert.Equal((Enum.Parse<Step>(step), hash), (decision.Step, decision.Hash));
        }

        // ── The claim store ─────────────────────────────────────────────────────────────────────────

        [Fact]
        public void TheSignedBlock_IsKeptBesideItsClaim_AcrossARestart_AndTheClaimStillRefusesAnyOtherBlock()
        {
            var a = NextBlock(1, 1_000);
            Assert.True(AttestationGuard.TryClaim(a));
            Assert.False(AttestationGuard.ClaimedBeforeStart(H));                     // made by this process

            AttestationGuard.ForgetMemoryForTests();                                   // a restart
            Assert.True(AttestationGuard.ClaimedBeforeStart(H));
            Assert.Equal(a.Hash, AttestationGuard.SignedBlockAt(H)?.Hash);
            Assert.False(AttestationGuard.TryClaim(NextBlock(2, 2_000)));
            Assert.True(AttestationGuard.TryClaim(a));                                 // the same block again
        }

        [Fact]
        public void InTheNodesDatabase_TheSignedBlockAndItsTransactions_AreReadBackAfterARestart()
        {
            AttestationGuard.UseDatabaseStoreForTests();
            var older = NextBlock(2, 7_000);
            older.Height = H - 5;
            older.Hash = older.GetBlockHash() + "-older";
            Assert.True(AttestationGuard.TryClaim(older));
            var a = NextBlock(1, 1_000);
            a.Transactions = new List<Transaction> { new() { Hash = "tx-1", FromAddress = "xFrom", ToAddress = "xTo", Amount = 1.5M, Fee = 0.1M, Timestamp = 1_000 } };
            Assert.True(AttestationGuard.TryClaim(a));

            AttestationGuard.ForgetMemoryForTests();
            var read = AttestationGuard.SignedBlockAt(H);
            Assert.Equal((a.Hash, a.PrevHash, "tx-1", 1.5M), (read?.Hash, read?.PrevHash, read?.Transactions.Single().Hash, read?.Transactions.Single().Amount));
            Assert.Null(AttestationGuard.SignedBlockAt(H - 5));                        // only the newest heights keep their block
            Assert.Equal(older.Hash, AttestationGuard.SignedAt(H - 5));                // the claim itself stays
        }

        // ── The caster after a restart, through the real certificate collector ─────────────────────

        [Fact]
        public async Task AfterEveryCasterStopped_TheBlockFourOfThemSigned_IsCertifiedAndCommitted_NotHeldAgainstANewOne()
        {
            var a = NextBlock(3, 1_000);
            var b = NextBlock(4, 2_000);                                                 // picked by caster 1 after the restart
            SignedThenRestarted(a);
            PeersAnswer(new() { [1] = Holding(1, b), [2] = Holding(2, a), [3] = Holding(3, a), [4] = Holding(4, a) });
            HoldersSignAgain(a, 2, 3, 4);

            Assert.True(BlockcasterNode.LooksAtHeldClaims(H));                         // a claim from before the restart
            await HeldClaimResolver.ResolveAsync(H);

            var committed = Assert.Single(_committed);
            Assert.Equal(a.Hash, committed.Hash);
            var cert = committed.ConsensusCertificate!;
            Assert.True(cert.Attestations.Count >= 3);
            Assert.All(cert.Attestations, x => Assert.True(SignatureService.VerifySignature(x.CasterAddress, Message(a), x.Signature)));
            Assert.Equal(a.Hash, AttestationGuard.SignedAt(H));
        }

        [Fact]
        public async Task ACasterThatSignedNothing_HelpsFinishTheHeldBlock_OnlyWhenTheRoundsNewBlockCannotWin()
        {
            var a = NextBlock(3, 1_000);
            PeersAnswer(new() { [1] = Holding(1, a), [2] = Holding(2, a), [3] = Holding(3, a), [4] = Holding(4, a) });
            HoldersSignAgain(a, 1, 2, 3, 4);
            await HeldClaimResolver.ResolveAsync(H);                                   // four hold A: help finish it
            Assert.Equal(a.Hash, Assert.Single(_committed).Hash);
            Assert.Equal(a.Hash, AttestationGuard.SignedAt(H));

            _committed.Clear();
            AttestationGuard.ResetForTests();
            PeersAnswer(new() { [1] = Holding(1, a) });                                  // one holds A, four are free
            await HeldClaimResolver.ResolveAsync(H);
            Assert.Empty(_committed);
            Assert.Null(AttestationGuard.SignedAt(H));                                 // and signs nothing
        }

        [Fact]
        public async Task AnAnswerWithoutItsCastersSignatureOverTheBlock_CountsForNothing()
        {
            var a = NextBlock(3, 1_000);
            // Four answers name A and carry it, signed with the wrong key: none proves its caster signed A.
            PeersAnswer(new() { [1] = Holding(1, a, forgedBy: 2), [2] = Holding(2, a, forgedBy: 3), [3] = Holding(3, a, forgedBy: 4), [4] = Holding(4, a, forgedBy: 1) });

            await HeldClaimResolver.ResolveAsync(H);

            Assert.Empty(_committed);
            Assert.Null(AttestationGuard.SignedAt(H));
        }

        [Fact]
        public async Task ABlockAPeerServes_CountsOnlyWhenItIsTheHashItClaims_OnThisTip()
        {
            var a = NextBlock(3, 1_000);
            var other = NextBlock(3, 9_000);
            Answer Serving(int i) => new() { Height = H, Hash = a.Hash, Block = other, Signature = SignedBy(i, other) };
            PeersAnswer(new() { [1] = Serving(1), [2] = Serving(2), [3] = Serving(3), [4] = Serving(4) });

            await HeldClaimResolver.ResolveAsync(H);

            Assert.Empty(_committed);
            Assert.Null(AttestationGuard.SignedAt(H));
        }

        [Fact]
        public async Task AHolderOfAnotherBlock_NeverSignsTheHeldOne()
        {
            var a = NextBlock(3, 1_000);
            var b = NextBlock(4, 2_000);
            SignedThenRestarted(b);
            PeersAnswer(new() { [1] = Holding(1, a), [2] = Holding(2, a), [3] = Holding(3, a), [4] = null });

            await HeldClaimResolver.ResolveAsync(H);

            Assert.Empty(_committed);
            Assert.Equal(b.Hash, AttestationGuard.SignedAt(H));
        }

        [Fact]
        public void ACasterLooksAtHeldClaims_AfterARestart_OrFromItsThirdRoundAtAHeight()
        {
            Assert.False(BlockcasterNode.LooksAtHeldClaims(H + 10));
            Assert.False(BlockcasterNode.LooksAtHeldClaims(H + 10));
            Assert.True(BlockcasterNode.LooksAtHeldClaims(H + 10));
        }

        [Fact]
        public void TheRoute_AnswersWithTheSignedBlockAndThisCastersSignature_OnlyForAHeightNotCommittedHere()
        {
            var a = NextBlock(3, 1_000);
            Assert.True(AttestationGuard.TryClaim(a));
            var controller = new ValidatorController { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };

            var open = JsonConvert.DeserializeObject<Answer>((string)((OkObjectResult)controller.GetSignedBlock(H).Result!).Value!)!;
            Assert.Equal(a.Hash, HeldClaimResolver.Proven(_casters[0].Address, open, H, _tip));

            Globals.LastBlock = a;
            var committed = JsonConvert.DeserializeObject<Answer>((string)((OkObjectResult)controller.GetSignedBlock(H).Result!).Value!)!;
            Assert.Null(committed.Hash);
            Assert.Null(committed.Block);
        }

        [Fact]
        public async Task ACasterWhoseBlockStoreMissesBlocks_SignsNothing()
        {
            var prior = Globals.DatabaseCorruptionDetected;
            try
            {
                // The incident's case, which is otherwise finished: four hold A. Flagged at startup, this caster signs nothing.
                var a = NextBlock(3, 1_000);
                PeersAnswer(new() { [1] = Holding(1, a), [2] = Holding(2, a), [3] = Holding(3, a), [4] = Holding(4, a) });
                HoldersSignAgain(a, 1, 2, 3, 4);
                Globals.DatabaseCorruptionDetected = true;

                await HeldClaimResolver.ResolveAsync(H);

                Assert.Empty(_committed);
                Assert.Null(AttestationGuard.SignedAt(H));
            }
            finally { Globals.DatabaseCorruptionDetected = prior; }
        }

        /// <summary>The casters' routes: GetAttestations serves what each signed; SubmitAttestation takes anything.</summary>
        private sealed class CasterRoutes : IHttpClientFactory
        {
            private readonly Dictionary<string, List<CasterAttestation>> _byIp;
            public CasterRoutes(Dictionary<string, List<CasterAttestation>> byIp) => _byIp = byIp;
            public HttpClient CreateClient(string name) => new(new Handler(_byIp));

            private sealed class Handler : HttpMessageHandler
            {
                private readonly Dictionary<string, List<CasterAttestation>> _byIp;
                public Handler(Dictionary<string, List<CasterAttestation>> byIp) => _byIp = byIp;
                protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
                {
                    var body = request.RequestUri!.AbsolutePath.Contains("/GetAttestations/") && _byIp.TryGetValue(request.RequestUri.Host, out var list)
                        ? JsonConvert.SerializeObject(list) : "[]";
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
                }
            }
        }
    }
}
