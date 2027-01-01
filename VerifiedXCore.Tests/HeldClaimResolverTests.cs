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
    /// collector. An answer counts only with its caster's signature over the block it names.
    ///
    /// A height split across blocks none of which can win is unstuck: a block that a quorum of members proved they cannot
    /// sign (each signed another block made at its time or later) is given up by its holders, who then sign only a block
    /// made after it. A claim not proven so is never given up.
    /// </summary>
    [Collection("DbContextSequential")]
    public partial class HeldClaimResolverTests : IDisposable
    {
        private const long Tip = 51_143;
        private const long H = Tip + 1;

        private readonly Block _priorLastBlock = Globals.LastBlock;
        private readonly string _priorAddress = Globals.ValidatorAddress;
        private readonly ConcurrentBag<Peers> _priorCasters = Globals.BlockCasters;
        private readonly IHttpClientFactory _priorFactory = Globals.HttpClientFactory;
        private readonly bool _priorIsCaster = Globals.IsBlockCaster;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly Func<Peers, long, TimeSpan, Task<Answer?>> _priorAsk = HeldClaimResolver.AskPeer;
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
            ConsensusAttestationStore.Prune(long.MaxValue);    // the process's own, with room for twelve casters a height: each test has casters of its own
            CasterMembershipStore.InvalidateCache();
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
            HeldClaimResolver.AskPeer = (peer, height, _) =>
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

        /// <summary>The committee's record for the height names these casters (all five when none are named).</summary>
        private void CommitteeRecord(params int[] members)
        {
            var named = members.Length == 0 ? Enumerable.Range(0, _casters.Count) : members;
            var record = new CasterMembershipRecord
            {
                RecordSeq = 1, EffectiveFromHeight = 0,
                Casters = named.Select(i => new CasterInfo { Address = _casters[i].Address, PeerIP = _casters[i].Ip, PublicKey = _casters[i].Pub }).ToList(),
            };
            DbContext.DB_Config!.GetCollection<CasterMembershipRecord>("rsrv_caster_membership").Upsert(record.RecordSeq, record);
            CasterMembershipStore.InvalidateCache();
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
        // Unless the two signatures are verified and in hand: the free caster's own finishes A at once.
        [InlineData("A,A,-,-,-", 0, "c4", "A", "Resume", "A", "A")]
        [InlineData("A,A,-,-,-", 0, "c0", "A", "Resume", "A")]
        // A caster holding another block never signs A.
        [InlineData("A,A,A,B,-", 0, "c3", "AB", "None", null)]
        // Members that did not answer, or did not prove what they signed, may have signed anything.
        [InlineData("A,A,-", 2, "c2", "A", "None", null)]
        [InlineData("A,A,-", 2, "c2", "A", "Resume", "A", "A")]
        // What is in hand never makes a caster sign another block than its own.
        [InlineData("A,A,B,-,-", 0, "c2", "AB", "None", null, "A")]
        // A held block nobody kept cannot be finished.
        [InlineData("A,A,A,A,-", 0, "c0", "", "None", null)]
        public void TheDecision_FinishesAHeldBlockThatCanStillWin(string signed, int unknown, string self, string withBody, string step, string? hash, string inHand = "")
        {
            var claims = signed.Split(',').Select((h, i) => ("c" + i, h == "-" ? "" : h)).ToDictionary(x => x.Item1, x => (string?)x.Item2);
            var decision = HeldClaimResolver.Decide(self, claims, unknown, required: 3, new HashSet<string>(withBody.Select(c => c.ToString()), StringComparer.Ordinal),
                lacksOnlyThis: new HashSet<string>(inHand.Select(c => c.ToString()), StringComparer.Ordinal));
            Assert.Equal((Enum.Parse<Step>(step), hash), (decision.Step, decision.Hash));
        }

        [Fact]
        public void TheDecision_GivesUpABlockAQuorumProvedItCannotSign_AndMovesOnlyToALaterOne()
        {
            // Five members, three needed. Two hold B (made first), two C, one D (made last): none can win as it is.
            var claims = new Dictionary<string, string?> { ["c0"] = "B", ["c1"] = "B", ["c2"] = "C", ["c3"] = "C", ["c4"] = "D" };
            var stamps = new Dictionary<string, long> { ["B"] = 1_000, ["C"] = 2_000, ["D"] = 3_000 };
            var bodies = new HashSet<string> { "B", "C", "D" };

            // Three members signed blocks made after B: B can never gather three. C and D are not so ruled out.
            Assert.Equal(new[] { "B" }, HeldClaimResolver.DeadClaims(claims, stamps, HeldClaimResolver.OneCommittee(claims, 0, 3)));
            // B's holders give it up and help C, which they may sign (made after B); C's holders finish it; D's holder waits.
            Assert.Equal(new HeldClaimResolver.Decision(Step.Resume, "C", true), HeldClaimResolver.Decide("c0", claims, 0, 3, bodies, stamps));
            Assert.Equal(new HeldClaimResolver.Decision(Step.Resume, "C"), HeldClaimResolver.Decide("c2", claims, 0, 3, bodies, stamps));
            Assert.Equal(new HeldClaimResolver.Decision(Step.None, null), HeldClaimResolver.Decide("c4", claims, 0, 3, bodies, stamps));

            // Another block made at B's own time counts against it too; a block made before it does not (and D, made before
            // all the others, is the one ruled out there).
            var same = new Dictionary<string, long>(stamps) { ["C"] = 1_000, ["D"] = 500 };
            Assert.Equal(new[] { "D" }, HeldClaimResolver.DeadClaims(claims, same, HeldClaimResolver.OneCommittee(claims, 0, 3)));
            // Two blocks made at one time rule each other out: neither's holders will sign the other.
            var tied = new Dictionary<string, long>(stamps) { ["C"] = 1_000 };
            Assert.Equal(new[] { "B", "C" }, HeldClaimResolver.DeadClaims(claims, tied, HeldClaimResolver.OneCommittee(claims, 0, 3)).OrderBy(h => h, StringComparer.Ordinal));
            // Then D, made after both, can win with every member: the free members leave it to the round, D's holder resumes it.
            Assert.Equal(new HeldClaimResolver.Decision(Step.None, null, true), HeldClaimResolver.Decide("c0", claims, 0, 3, bodies, tied));
            Assert.Equal(new HeldClaimResolver.Decision(Step.Resume, "D"), HeldClaimResolver.Decide("c4", claims, 0, 3, bodies, tied));

            // Without proof (a member unknown, so only two members are known to rule B out), nothing is given up.
            var unproven = new Dictionary<string, string?>(claims);
            unproven.Remove("c4");
            Assert.Empty(HeldClaimResolver.DeadClaims(unproven, stamps, HeldClaimResolver.OneCommittee(unproven, 1, 3)));
            // (B can then still win with the unknown member: its holder offers it again, as before.)
            Assert.Equal(new HeldClaimResolver.Decision(Step.Resume, "B"), HeldClaimResolver.Decide("c0", unproven, 1, 3, bodies, stamps));
            // And without the blocks' times, never.
            Assert.Empty(HeldClaimResolver.DeadClaims(claims, new Dictionary<string, long>(), HeldClaimResolver.OneCommittee(claims, 0, 3)));
        }

        // ── The claim store ─────────────────────────────────────────────────────────────────────────

        [Fact]
        public void AClaimIsGivenUpOnlyWhenReleased_ThenOnlyForABlockMadeAfterIt_AndThatSurvivesARestart()
        {
            var b = NextBlock(1, 2_000);
            Assert.True(AttestationGuard.TryClaim(b));
            Assert.False(AttestationGuard.TryClaim(NextBlock(2, 3_000)));                  // not released: refused
            Assert.False(AttestationGuard.Release(H, "another-hash"));                     // only the claim itself is released
            Assert.True(AttestationGuard.Release(H, b.Hash));

            AttestationGuard.ForgetMemoryForTests();                                       // a restart
            Assert.True(AttestationGuard.ReleasedAt(H));
            Assert.False(AttestationGuard.TryClaim(NextBlock(2, 1_000)));                  // made before B
            Assert.False(AttestationGuard.TryClaim(NextBlock(2, 2_000)));                  // made at B's time
            Assert.False(AttestationGuard.TryClaim(H, NextBlock(2, 9_000).Hash));          // a hash alone has no time
            var later = NextBlock(2, 3_000);
            Assert.True(AttestationGuard.TryClaim(later));
            Assert.Equal(later.Hash, AttestationGuard.SignedAt(H));
            Assert.Equal(later.Hash, AttestationGuard.SignedBlockAt(H)?.Hash);

            AttestationGuard.ForgetMemoryForTests();
            Assert.False(AttestationGuard.ReleasedAt(H));                                  // the new claim holds as any claim does
            Assert.False(AttestationGuard.TryClaim(b));
            Assert.False(AttestationGuard.TryClaim(NextBlock(3, 4_000)));
        }

        [Fact]
        public void AClaimWhoseBlocksTimeIsNotKnown_IsNeverReleased()
        {
            Assert.True(AttestationGuard.TryClaim(H, "claimed-before-the-block-was-kept"));
            Assert.False(AttestationGuard.Release(H, "claimed-before-the-block-was-kept"));
            Assert.False(AttestationGuard.TryClaim(NextBlock(2, 9_000)));
        }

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
        public async Task AHeightSplitSoNoBlockCanWin_IsFinished_ByTheHoldersOfABlockAQuorumRuledOut()
        {
            CommitteeRecord();
            var b = NextBlock(3, 1_000);
            var c = NextBlock(4, 2_000);
            var d = NextBlock(1, 3_000);
            SignedThenRestarted(b);                                                        // this caster and caster 1 hold B
            PeersAnswer(new() { [1] = Holding(1, b), [2] = Holding(2, c), [3] = Holding(3, c), [4] = Holding(4, d) });
            HoldersSignAgain(c, 2, 3);

            await HeldClaimResolver.ResolveAsync(H);

            var committed = Assert.Single(_committed);
            Assert.Equal(c.Hash, committed.Hash);
            Assert.True(committed.ConsensusCertificate!.Attestations.Count >= 3);
            Assert.All(committed.ConsensusCertificate.Attestations, x => Assert.True(SignatureService.VerifySignature(x.CasterAddress, Message(c), x.Signature)));
            Assert.Equal(c.Hash, AttestationGuard.SignedAt(H));                          // it moved to C, made after B
        }

        [Fact]
        public async Task AHolderWhoseBlockIsNotProvenRuledOut_KeepsItsClaim()
        {
            CommitteeRecord();
            var b = NextBlock(3, 1_000);
            var c = NextBlock(4, 2_000);
            var d = NextBlock(1, 3_000);
            SignedThenRestarted(b);
            // The third member against B does not prove what it signed: only two are known to rule B out.
            PeersAnswer(new() { [1] = Holding(1, b), [2] = Holding(2, c), [3] = Holding(3, c), [4] = Holding(4, d, forgedBy: 1) });
            HoldersSignAgain(c, 2, 3);

            await HeldClaimResolver.ResolveAsync(H);

            Assert.Empty(_committed);
            Assert.Equal(b.Hash, AttestationGuard.SignedAt(H));
            Assert.False(AttestationGuard.ReleasedAt(H));
        }

        [Fact]
        public async Task AHolderOfAGivenUpBlock_NeverSignsOneMadeBeforeIt()
        {
            CommitteeRecord();
            // B (this caster's) was made last; C and D before it. Three members signed C or D, but those are older: they
            // can still sign B, so B is not ruled out, and nothing older than B is ever signed here.
            var b = NextBlock(3, 3_000);
            var c = NextBlock(4, 2_000);
            var d = NextBlock(1, 1_000);
            SignedThenRestarted(b);
            PeersAnswer(new() { [1] = Holding(1, b), [2] = Holding(2, c), [3] = Holding(3, c), [4] = Holding(4, d) });
            HoldersSignAgain(c, 2, 3);

            await HeldClaimResolver.ResolveAsync(H);

            Assert.Empty(_committed);
            Assert.Equal(b.Hash, AttestationGuard.SignedAt(H));
            Assert.False(AttestationGuard.ReleasedAt(H));
        }

        [Fact]
        public async Task ABlockServedWithItsTimeMovedIntoItsTransactionCount_ProvesNothing()
        {
            // X was made before B, so its holders may still sign B. Its hash joins its time (1500) and its transaction count (12):
            // a copy dated 15001 with a count of 2 hashes the same, and its holders' signatures still verify. It would put X
            // after B and rule B out with D's holder; it must count for nothing.
            CommitteeRecord();
            var b = NextBlock(3, 2_000);
            var x = NextBlock(4, 1_500);
            x.Transactions = Enumerable.Range(0, 12).Select(i => new Transaction { Hash = (i + 1).ToString("x2").PadLeft(64, '0') }).ToList();
            x.NumOfTx = 12;
            x.MerkleRoot = x.MerkleRootOf();
            x.Hash = x.GetBlockHash();
            var moved = JsonConvert.DeserializeObject<Block>(JsonConvert.SerializeObject(x))!;
            moved.Timestamp = 15_001;
            moved.NumOfTx = 2;
            Assert.Equal(x.Hash, moved.GetBlockHash());
            var d = NextBlock(1, 3_000);
            SignedThenRestarted(b);
            PeersAnswer(new() { [1] = Holding(1, b), [2] = Holding(2, moved), [3] = Holding(3, moved), [4] = Holding(4, d) });

            await HeldClaimResolver.ResolveAsync(H);

            Assert.Equal(b.Hash, AttestationGuard.SignedAt(H));
            Assert.False(AttestationGuard.ReleasedAt(H));
            Assert.False(AttestationGuard.TimeIsBound(moved));
            Assert.True(AttestationGuard.TimeIsBound(x));
        }

        [Fact]
        public async Task AnAnswerWhoseBlockCannotBeRead_CountsAsUnknown_AndTheRoundGoesOn()
        {
            // Three hold A and answer; two of the answers carry A with a transaction list that cannot be read (a missing entry,
            // a hash that is not hex). Those two count as unknown, A still has its holder, and the round is not ended.
            CommitteeRecord();
            var a = NextBlock(3, 1_000);
            Answer Broken(int i, Transaction? tx)
            {
                var copy = JsonConvert.DeserializeObject<Block>(JsonConvert.SerializeObject(a))!;
                copy.Transactions = new List<Transaction> { tx! };
                copy.NumOfTx = 1;                                                          // the count agrees: only the list cannot be read
                return new Answer { Height = H, Hash = a.Hash, Block = copy, Signature = SignedBy(i, a) };
            }
            PeersAnswer(new() { [1] = Broken(1, null), [2] = Broken(2, new Transaction { Hash = "not-hex" }), [3] = Holding(3, a) });
            HoldersSignAgain(a, 3);

            var resolved = await HeldClaimResolver.ResolveAsync(H);                       // returns; nothing thrown

            Assert.False(resolved);                                                        // one holder known: the round's block can win
            Assert.False(AttestationGuard.TimeIsBound(Broken(1, null).Block));
            Assert.False(AttestationGuard.TimeIsBound(Broken(2, new Transaction { Hash = "not-hex" }).Block));
            Assert.Null(HeldClaimResolver.Proven(_casters[1].Address, Broken(1, null), H, _tip));
        }

        [Fact]
        public async Task WithoutACommitteeRecord_NoClaimIsGivenUp()
        {
            // The same split as above, in the legacy era: the caster set is made up from this node's peers, which is not what
            // verifies the block, so nothing is given up.
            var b = NextBlock(3, 1_000);
            var c = NextBlock(4, 2_000);
            var d = NextBlock(1, 3_000);
            SignedThenRestarted(b);
            PeersAnswer(new() { [1] = Holding(1, b), [2] = Holding(2, c), [3] = Holding(3, c), [4] = Holding(4, d) });
            HoldersSignAgain(c, 2, 3);

            await HeldClaimResolver.ResolveAsync(H);

            Assert.Empty(_committed);
            Assert.Equal(b.Hash, AttestationGuard.SignedAt(H));
            Assert.False(AttestationGuard.ReleasedAt(H));
        }

        [Fact]
        public async Task ACommitteeViewSmallerThanTheCastersKnown_NeverLowersWhatGivingUpNeeds()
        {
            // This node's record names three casters (two needed), though it knows of five: two members against B would
            // rule it out in the record's view, but not among five, where three are needed. Nothing is given up.
            CommitteeRecord(0, 3, 4);
            var b = NextBlock(3, 1_000);
            var x = NextBlock(4, 2_000);
            SignedThenRestarted(b);
            PeersAnswer(new() { [3] = Holding(3, x), [4] = Holding(4, x) });

            await HeldClaimResolver.ResolveAsync(H);

            Assert.Equal(b.Hash, AttestationGuard.SignedAt(H));
            Assert.False(AttestationGuard.ReleasedAt(H));
            // The rule itself: the known casters' quorum is a floor on the members against.
            var claims = new Dictionary<string, string?> { ["c0"] = "B", ["c3"] = "X", ["c4"] = "X" };
            var stamps = new Dictionary<string, long> { ["B"] = 1_000, ["X"] = 2_000 };
            var members = new HashSet<string> { "c0", "c3", "c4" };
            Assert.Equal(new[] { "B" }, HeldClaimResolver.DeadClaims(claims, stamps, _ => new HeldClaimResolver.Verifier(members, 2, 2)));
            Assert.Empty(HeldClaimResolver.DeadClaims(claims, stamps, _ => new HeldClaimResolver.Verifier(members, 2, 3)));
            // And members outside the block's attestors never count against it.
            Assert.Empty(HeldClaimResolver.DeadClaims(claims, stamps, _ => new HeldClaimResolver.Verifier(new HashSet<string> { "c0", "c1", "c2" }, 2, 2)));
        }

        [Fact]
        public void ACastersLaterAttestation_IsKeptBesideItsEarlierOne_AndServedForItsOwnBlock()
        {
            var b = NextBlock(3, 1_000);
            var c = NextBlock(4, 2_000);
            var who = _casters[2];
            const long height = H;
            ConsensusAttestationStore.Prune(long.MaxValue);                                 // the store is the process's own
            CasterAttestation Att(Block x) => new() { CasterAddress = who.Address, Signature = SignedBy(2, x) };
            Assert.True(ConsensusAttestationStore.TryAdd(height, who.Address, b.Hash, Att(b), out _));
            Assert.False(ConsensusAttestationStore.TryAdd(height, who.Address, b.Hash, Att(b), out var dup));
            Assert.Equal("Duplicate attestation for caster", dup);
            Assert.True(ConsensusAttestationStore.TryAdd(height, who.Address, c.Hash, Att(c), out _));

            Assert.Equal(Att(c).Signature, ConsensusAttestationStore.GetForHeight(height).First().Signature);   // the newest first
            Assert.Equal(Att(b).Signature, Assert.Single(ConsensusAttestationStore.GetForHeight(height, b.Hash)).Signature);
            Assert.Equal(Att(c).Signature, Assert.Single(ConsensusAttestationStore.GetForHeight(height, c.Hash)).Signature);
            // One signature under another spelling of the hash is the same entry, and is served for the block's own spelling.
            Assert.False(ConsensusAttestationStore.TryAdd(height, who.Address, c.Hash.ToUpperInvariant(), Att(c), out _));
            Assert.Single(ConsensusAttestationStore.GetForHeight(height, c.Hash.ToUpperInvariant()));
            // A caster keeps a few blocks at a height, never more.
            for (var i = 0; i < ConsensusAttestationStore.MaxBlocksPerCaster + 2; i++)
                ConsensusAttestationStore.TryAdd(height, who.Address, "other-" + i, new CasterAttestation { CasterAddress = who.Address, Signature = "s" + i }, out _);
            Assert.Equal(ConsensusAttestationStore.MaxBlocksPerCaster, ConsensusAttestationStore.GetForHeight(height).Count);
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
            var open = AnsweredByTheRoute();
            Assert.Equal(a.Hash, HeldClaimResolver.Proven(_casters[0].Address, open, H, _tip));

            Globals.LastBlock = a;
            var controller = new ValidatorController { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };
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
