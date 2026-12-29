using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Controllers;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The restart floor. On every start, once synced, a node signs nothing slashable at or below its count tip + 13 (the
    /// larger of the tip its databases opened at and the tip it synced to), from Globals.SlashableMessageV2Height: a disk
    /// restored by up to 12 blocks cannot sign a height it signed before. A new attestation is made only for the node's tip
    /// or a block on it, what the node signs is on disk before the signature exists, and only the operator's resume
    /// statement lifts the floor early. A caster under any silence reports Casting = false, and the absence timer of its
    /// peers allows a short silence. Each path through its production entry point, the node started as production starts
    /// it: no tip in memory until the databases are open.
    /// </summary>
    public partial class HeldClaimResolverTests
    {
        private sealed class RestartState : IDisposable
        {
            private readonly bool _priorResyncing = Globals.IsResyncing;
            private readonly bool _priorCaster = Globals.IsBlockCaster;
            private readonly IReadOnlyList<ChainEpochs.Entry> _priorEpochs = Globals.ChainEpochList;
            public void Dispose()
            {
                Globals.IsResyncing = _priorResyncing;
                Globals.IsBlockCaster = _priorCaster;
                Globals.ChainEpochList = _priorEpochs;
                ForkRecoveryUtility.SetRecoveryInProgressForTests(false);
                CasterSeatService.ResetForTests();
            }
        }

        /// <summary>A block at <paramref name="height"/> whose hash and parent are hashes a V2 text can carry.</summary>
        private static Block HexBlock(long height) =>
            new() { Height = height, Hash = height.ToString("x").PadLeft(64, 'a'), PrevHash = (height - 1).ToString("x").PadLeft(64, 'a'), Transactions = new List<Transaction>() };

        /// <summary>The next block on <paramref name="parent"/>, its hash its own.</summary>
        private Block On(Block parent, int producer = 3, long timestamp = 1_000)
        {
            var block = new Block
            {
                Height = parent.Height + 1, Version = 4, PrevHash = parent.Hash, Timestamp = timestamp, Validator = _casters[producer].Address, ValidatorAnswer = "a",
                ChainRefId = "test-chain", Transactions = new List<Transaction>(),
            };
            block.MerkleRoot = block.MerkleRootOf();
            block.Hash = block.GetBlockHash();
            return block;
        }

        /// <summary>
        /// The node starts with <paramref name="stored"/> as the tip of its block store: no tip in memory (production's -1),
        /// not synced, the databases opened through start-up, then the stored tip read into memory.
        /// </summary>
        private void StartWithStoredTip(Block stored)
        {
            if (BlockchainData.GetBlocks().FindOne(x => x.Height == stored.Height) == null)
                BlockchainData.GetBlocks().InsertSafe(stored);
            Globals.LastBlock = new Block { Height = -1 };
            Globals.IsChainSynced = false;
            Restart();
            Assert.Equal(-1, Globals.LastBlock.Height);
            Globals.LastBlock = stored;
        }

        /// <summary>The sync transition, as start-up makes it at the tip in memory.</summary>
        private static void SyncedAtTheTip()
        {
            Globals.IsChainSynced = true;
            SigningRecord.OnSynced(Globals.LastBlock.Height);
        }

        /// <summary>Whether the judge path (the round's certificate attach) signed <paramref name="block"/>.</summary>
        private static async Task<bool> JudgeSigns(Block block)
        {
            await ConsensusCertificateHelper.TryAttachCertificateAsync(block, block.Validator, maxPollRounds: 1);
            return AttestationGuard.SignedAt(block.Height) == block.Hash;
        }

        private static string Why(Block block)
        {
            AttestationGuard.SignFor(block, out var why);
            return why;
        }

        private static JObject HealthNow() =>
            JObject.Parse((string)((OkObjectResult)new ValidatorController().Health().Result!).Value!);

        // ── §10.1 and §10.2: below the V2 height nothing changes; from it, the floor ───────────────────────────────

        [Fact]
        public async Task BelowTheV2Height_ARestartSignsTheNextHeightAtOnce_InTheV1Text()
        {
            using var state = new SigningRecordState();
            using var restart = new RestartState();
            var tip = HexBlock(Tip);
            StartWithStoredTip(tip);
            SyncedAtTheTip();
            var capture = new SubmitCapture(_storedByIp);
            Globals.HttpClientFactory = capture;

            var next = On(tip);
            Assert.True(await JudgeSigns(next));
            var v1 = ConsensusMessageFormatter.FormatAttestationV1(next.Height, next.Hash, next.Validator, next.PrevHash);
            Assert.All(TextsSent(capture, next), sent => Assert.True(SignatureService.VerifySignature(_casters[0].Address, v1, sent.Signature)));
            Assert.Null(SigningRecord.Refusal(Tip + 2));
        }

        /// <summary>Also the R-8b mutation: a floor of 12 would sign tip + 13, the height a disk restored by 12 blocks signed.</summary>
        [Fact]
        public async Task FromTheV2Height_ARestartRefusesTipPlus1ThroughTipPlus13_AndSignsTipPlus14()
        {
            using var state = new SigningRecordState();
            using var restart = new RestartState();
            using var gate = new V2Gate(1);
            var tip = HexBlock(Tip);
            StartWithStoredTip(tip);
            Assert.Contains("waiting to sync", SigningRecord.Refusal(Tip + 1));       // nothing before the count
            SyncedAtTheTip();

            var parent = tip;
            for (var k = 1; k <= 13; k++)
            {
                var block = On(parent);
                Assert.False(await JudgeSigns(block), $"tip + {k} was signed under the floor");
                Assert.Contains($"restart floor through height {Tip + 13}", Why(block));
                Globals.LastBlock = parent = block;                                    // the others certify it without this node
            }
            Assert.True(await JudgeSigns(On(parent)));                                 // tip + 14
            Assert.Equal(13, SigningRecord.RestartFloorBlocks);
        }

        // ── §10.2b and §10.4: the count tip ─────────────────────────────────────────────────────────────────────

        [Fact]
        public void TheCountTip_IsTheTipAtOpen_WhenTheSyncedTipIsLower()
        {
            using var state = new SigningRecordState();
            using var restart = new RestartState();
            using var gate = new V2Gate(1);
            StartWithStoredTip(HexBlock(Tip));
            Globals.LastBlock = HexBlock(Tip - 30);                                     // a reorg before the count moved the tip down
            SyncedAtTheTip();
            Assert.Contains($"restart floor through height {Tip + 13}", SigningRecord.Refusal(Tip - 4));
            Assert.Contains($"restart floor through height {Tip + 13}", Why(On(Globals.LastBlock)));
        }

        /// <summary>Also the R-10 mutation "count during a resync": a count at the restored tip would end the floor too soon.</summary>
        [Fact]
        public void TheFloorIsNotCounted_WhileResyncingOrRecovering_NorWhileCatchingUp()
        {
            using var state = new SigningRecordState();
            using var restart = new RestartState();
            using var gate = new V2Gate(1);
            StartWithStoredTip(HexBlock(Tip));

            Globals.LastBlock = HexBlock(Tip + 40);                                     // catching up: not synced yet
            Assert.Contains("waiting to sync", SigningRecord.Refusal(Tip + 41));

            Globals.IsResyncing = true;                                                 // synced, but in a resync
            SyncedAtTheTip();
            Assert.Contains("waiting to sync", SigningRecord.Refusal(Tip + 41));
            Globals.IsResyncing = false;
            ForkRecoveryUtility.SetRecoveryInProgressForTests(true);                    // or a fork recovery
            Assert.Contains("waiting to sync", SigningRecord.Refusal(Tip + 41));
            ForkRecoveryUtility.SetRecoveryInProgressForTests(false);

            Globals.LastBlock = HexBlock(Tip + 60);                                     // the recovery ends at the real tip
            Assert.Contains($"restart floor through height {Tip + 73}", SigningRecord.Refusal(Tip + 61));
            Assert.Contains($"restart floor through height {Tip + 73}", SigningRecord.Refusal(Tip + 73));
            Assert.Null(SigningRecord.Refusal(Tip + 74));
        }

        // ── §10.2c: durable before signing ───────────────────────────────────────────────────────────────────────

        /// <summary>What LiteDB can recover from the files on disk before the live store closes or checkpoints.</summary>
        private static LiteDB.BsonDocument? OnDisk(string collection, LiteDB.BsonValue id)
        {
            // Take a fresh copy of the data and committed log together. Never flush the live store here.
            var folder = Directory.CreateDirectory(Path.Combine(_copies, Guid.NewGuid().ToString("N"))).FullName;
            var file = DbContext.RSRV_DB_CONFIG;
            var copy = Path.Combine(folder, file);
            var source = GetPathUtility.GetDatabasePath();
            File.Copy(Path.Combine(source, file), copy);
            var log = Path.GetFileNameWithoutExtension(file) + "-log" + Path.GetExtension(file);
            if (File.Exists(Path.Combine(source, log))) File.Copy(Path.Combine(source, log), Path.Combine(folder, log));
            using var second = new LiteDB.LiteDatabase(new LiteDB.ConnectionString { Filename = copy, Connection = LiteDB.ConnectionType.Direct });
            return second.GetCollection(collection).FindById(id);
        }

        private static readonly string _copies = Path.Combine(Path.GetTempPath(), $"restart_floor_copies_{Guid.NewGuid():N}");

        /// <summary>Also the R-10 mutation "claims not durable": LiteDB's commit returns before its pages are written.</summary>
        [Fact]
        public void TheClaim_TheElectionMark_AndTheSilence_AreOnDisk_BeforeTheSignatureIsMade()
        {
            using var state = new SigningRecordState();
            using var restart = new RestartState();
            using var gate = new V2Gate(1);
            AttestationGuard.UseDatabaseStoreForTests();
            var tip = HexBlock(Tip);
            Globals.LastBlock = tip;
            try
            {
                // The signature cannot be made (the key's public half is not hex): the claim written before it is what is on disk.
                var accounts = AccountData.GetAccounts();
                var me = _casters[0].Address;
                var self = accounts.FindOne(a => a.Address == me);
                self.PublicKey = "04zz";
                accounts.UpdateSafe(self);
                var block = On(tip);
                Assert.Null(AttestationGuard.SignFor(block, out var why));
                Assert.Contains("could not be signed", why);
                var claim = OnDisk("rsrv_attestation_signed", block.Height)!["Claims"].AsArray.Single().AsDocument;
                Assert.Equal(block.Hash, claim["Hash"].AsString);
                Assert.False(string.IsNullOrEmpty(claim["Text"].AsString));
                Assert.True(claim["Signature"].IsNull);

                Assert.True(CasterMembershipStore.TryMarkElectionSigned("an-epoch", 0, "a-record", Tip, Tip + 1, Tip - 20));
                Assert.Equal("a-record", OnDisk("rsrv_vree_signed", "an-epoch|0")!["RecordHash"].AsString);

                Assert.Equal(Tip + 5, SigningRecord.Silence(Tip + 5, "a test"));
                Assert.Equal(Tip + 5, OnDisk(SigningRecord.COLLECTION_NAME, 1)!["SilencedThrough"].AsInt64);
            }
            finally { try { Directory.Delete(_copies, recursive: true); } catch { } }
        }

        // ── §10.2d: a new chain ─────────────────────────────────────────────────────────────────────────────────

        [Fact]
        public async Task AGenesisStart_WithEveryGateAt0_SignsBlock1_OnlyAfterTheResume()
        {
            using var state = new SigningRecordState();
            using var restart = new RestartState();
            using var gate = new V2Gate(0);
            var genesis = HexBlock(0);
            StartWithStoredTip(genesis);
            SyncedAtTheTip();

            var first = On(genesis);
            Assert.False(await JudgeSigns(first));
            Assert.Contains("restart floor through height 13", Why(first));

            var (resumed, _) = SigningRecord.ResumeAfterRestart(SigningRecord.ResumeStatementPhrase);
            Assert.True(resumed);
            Assert.True(await JudgeSigns(first));
        }

        // ── §10.3: what was signed is still served ──────────────────────────────────────────────────────────────

        [Fact]
        public async Task AHeldClaim_IsServedInsideTheFloor_ByteForByte()
        {
            using var state = new SigningRecordState();
            using var restart = new RestartState();
            using var gate = new V2Gate(1);
            var tip = HexBlock(Tip);
            StartWithStoredTip(tip);
            SyncedAtTheTip();
            Assert.True(SigningRecord.ResumeAfterRestart(SigningRecord.ResumeStatementPhrase).Resumed);
            var capture = new SubmitCapture(_storedByIp);
            Globals.HttpClientFactory = capture;
            var a = On(tip);
            Assert.True(await JudgeSigns(a));
            var stored = AnsweredByTheRoute();

            StartWithStoredTip(tip);                                                    // a restart: the floor again
            SyncedAtTheTip();
            Assert.Contains("restart floor", SigningRecord.Refusal(H));
            capture.Submitted.Clear();
            await ConsensusCertificateHelper.TryAttachCertificateAsync(a, a.Validator, maxPollRounds: 1);
            Assert.NotEmpty(TextsSent(capture, a));
            Assert.All(TextsSent(capture, a), sent => Assert.Equal((stored.Text, stored.Signature), sent));
            var answer = AnsweredByTheRoute();
            Assert.Equal((a.Hash, stored.Text, stored.Signature), (answer.Hash, answer.Text, answer.Signature));
        }

        // ── §10.5 and §10.6: the route check ────────────────────────────────────────────────────────────────────

        /// <summary>Also the R-10 mutation "route check off": a block above the tip + 1 would be signed past what the floor bounds.</summary>
        [Fact]
        public async Task FromTheV2Height_OnlyTheTipOrABlockOnIt_IsSigned_AndBelowItAnyBlockIsClaimed()
        {
            using var state = new SigningRecordState();
            var tip = HexBlock(Tip);
            Globals.LastBlock = tip;
            var twoUp = On(On(tip));
            var sibling = HexBlock(Tip);
            sibling.Hash = new string('b', 64);
            var otherParent = On(sibling);
            Assert.Equal(H, otherParent.Height);

            using (new V2Gate(1))
            {
                var capture = new SubmitCapture(_storedByIp);
                Globals.HttpClientFactory = capture;
                Assert.Contains("nor on it", Why(twoUp));
                Assert.Contains("nor on it", Why(otherParent));
                await ConsensusAttestationPublisher.PublishLocalAsync(twoUp);
                Assert.Empty(TextsSent(capture, twoUp));
                Assert.Null(AttestationGuard.SignedAt(twoUp.Height));

                // The publisher's path: the block this node committed, signed after local acceptance.
                BlockchainData.GetBlocks().InsertSafe(tip);
                var committed = On(tip);
                Globals.LastBlock = committed;
                await ConsensusAttestationPublisher.PublishLocalAsync(committed);
                Assert.Equal(committed.Hash, AttestationGuard.SignedAt(committed.Height));
                Assert.NotEmpty(TextsSent(capture, committed));
            }

            AttestationGuard.ResetForTests();
            Globals.LastBlock = tip;
            Assert.True(AttestationGuard.TryClaim(twoUp));                              // below the V2 height, as before
            Assert.True(AttestationGuard.TryClaim(otherParent));
        }

        [Fact]
        public void AnElectionMark_ReadAtAStaleTip_IsRefusedFromTheV2Height_AndMadeBelowIt()
        {
            using var state = new SigningRecordState();
            Globals.LastBlock = HexBlock(Tip);
            using (new V2Gate(1))
            {
                Assert.False(CasterMembershipStore.TryMarkElectionSigned("stale", 0, "a-record", Tip - 1, Tip, Tip - 1));
                Assert.Contains("not this node's tip", SigningRecord.ElectionRefusal(Tip - 1, Tip, Tip - 1));
                Assert.True(CasterMembershipStore.TryMarkElectionSigned("current", 0, "a-record", Tip, Tip + 1, Tip));
            }
            using (new V2Gate(Tip + 2))                                                 // the record takes effect below it
                Assert.True(CasterMembershipStore.TryMarkElectionSigned("stale-below", 0, "a-record", Tip - 1, Tip, Tip - 1));
        }

        // ── §10.8 and §10.12: Casting, SilencedThrough, and a committee that restarted together ──────────────────

        [Fact]
        public void CastingIsFalse_UnderTheMissingRecordSilence_Today_AndUnderTheFloor_FromTheV2Height()
        {
            using var state = new SigningRecordState();
            using var restart = new RestartState();
            Globals.IsBlockCaster = true;
            CasterSeatService.ConfirmCasting("a test");
            Globals.SigningRecordBlocks = 600;
            var tip = HexBlock(Tip);

            // No V2 height set: a node that started with no record signs nothing, and says so.
            Globals.LastBlock = new Block { Height = -1 };
            Globals.IsChainSynced = false;
            BlockchainData.GetBlocks().InsertSafe(tip);
            Restart(withoutConfig: true);
            Globals.LastBlock = tip;
            Assert.False(CasterSeatService.CastingNow);
            Assert.Equal(long.MaxValue, (long)HealthNow()["SilencedThrough"]!);
            SyncedAtTheTip();
            Assert.False(CasterSeatService.CastingNow);
            var health = HealthNow();
            Assert.False((bool)health["Casting"]!);
            Assert.Equal(Tip + 600, (long)health["SilencedThrough"]!);

            // A start with the record there, below the V2 height: the floor is inert, and nothing is reported.
            SigningRecord.ResetForTests();
            StartWithStoredTip(tip);
            SyncedAtTheTip();
            Assert.True(CasterSeatService.CastingNow);
            Assert.Equal(0, (long)HealthNow()["SilencedThrough"]!);

            using (new V2Gate(1))
            {
                StartWithStoredTip(tip);
                Assert.False(CasterSeatService.CastingNow);
                Assert.Equal(long.MaxValue, (long)HealthNow()["SilencedThrough"]!);   // pending: unknown, so long
                SyncedAtTheTip();
                health = HealthNow();
                Assert.False((bool)health["Casting"]!);
                Assert.Equal(Tip + 13, (long)health["SilencedThrough"]!);
                Assert.True(SigningRecord.ResumeAfterRestart(SigningRecord.ResumeStatementPhrase).Resumed);
                health = HealthNow();
                Assert.True((bool)health["Casting"]!);
                Assert.Equal(0, (long)health["SilencedThrough"]!);
            }
        }

        /// <summary>Health of this node, served at every committee member's address: each member restarted the same way.</summary>
        private sealed class HealthEverywhere : IHttpClientFactory
        {
            public HttpClient CreateClient(string name) => new(new Handler());
            private sealed class Handler : HttpMessageHandler
            {
                protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
                    Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(HealthNow().ToString()) });
            }
        }

        [Theory]
        [InlineData(3)]
        [InlineData(4)]
        [InlineData(5)]
        public async Task ACommitteeThatRestartedTogether_IsUnreachable_ForTheElection_UntilItResumes(int size)
        {
            using var state = new SigningRecordState();
            using var restart = new RestartState();
            using var gate = new V2Gate(1);
            Globals.IsBlockCaster = true;
            CasterSeatService.ConfirmCasting("a test");
            var tip = HexBlock(Tip);
            StartWithStoredTip(tip);
            SyncedAtTheTip();
            Globals.HttpClientFactory = new HealthEverywhere();
            var known = _casters.Take(size).Select(c => new NetworkStallSurvey.Node { Ip = c.Ip, Address = c.Address, IsCommittee = true }).ToList();
            var quorum = ConsensusQuorum.Required(size);

            var replies = await NetworkStallSurvey.CollectAsync(known);
            Assert.All(replies, r => Assert.Equal((Tip, false, Tip + 13), (r.Height, r.Casting, r.SilencedThrough)));
            Assert.True(VreeElection.CommitteeUnreachable(known, replies, Tip, quorum));
            // A floored candidate is down for the election: seated, it would sign nothing for 13 blocks.
            var candidates = known.Select(k => (k.Address, k.Ip, Seated: false)).ToList();
            Assert.Equal(size, VreeElection.DownAmong(candidates, replies, Tip).Count);

            Assert.True(SigningRecord.ResumeAfterRestart(SigningRecord.ResumeStatementPhrase).Resumed);
            replies = await NetworkStallSurvey.CollectAsync(known);
            Assert.False(VreeElection.CommitteeUnreachable(known, replies, Tip, quorum));
            Assert.Empty(VreeElection.DownAmong(candidates, replies, Tip));
        }

        // ── §10.9: the absence timer ────────────────────────────────────────────────────────────────────────────

        /// <summary>Each member's Health, by its address.</summary>
        private sealed class HealthByIp : IHttpClientFactory
        {
            public readonly Dictionary<string, string> Bodies = new(StringComparer.Ordinal);
            public HttpClient CreateClient(string name) => new(new Handler(this));
            private sealed class Handler : HttpMessageHandler
            {
                private readonly HealthByIp _owner;
                public Handler(HealthByIp owner) => _owner = owner;
                protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
                    Task.FromResult(_owner.Bodies.TryGetValue(request.RequestUri!.Host, out var body)
                        ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) }
                        : new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            }
        }

        [Fact]
        public async Task TheAbsenceTimer_AllowsASilenceUpTo25BlocksPastTheObserversTip_AndNoMore()
        {
            using var state = new SigningRecordState();
            using var restart = new RestartState();
            Globals.IsBlockCaster = true;
            CasterSeatService.ConfirmCasting("a test");
            CommitteeRecord();
            Globals.LastBlock = HexBlock(Tip);
            var health = new HealthByIp();
            Globals.HttpClientFactory = health;
            string Body(bool casting, long? silencedThrough) => silencedThrough is { } s
                ? JsonConvert.SerializeObject(new { Height = Tip, Casting = casting, SilencedThrough = s })
                : JsonConvert.SerializeObject(new { Height = Tip, Casting = casting });
            health.Bodies[_casters[1].Ip] = Body(false, Tip + 25);                       // a restart floor: present
            health.Bodies[_casters[2].Ip] = Body(false, Tip + 26);                       // longer: absent
            health.Bodies[_casters[3].Ip] = Body(false, 0);                              // not casting, no silence: absent
            health.Bodies[_casters[4].Ip] = Body(true, null);                            // an old build, casting: present

            await CasterSeatService.ObserveCommitteeAsync();
            var now = TimeUtil.GetTime();
            Assert.Null(CasterSeatService.AbsentSeconds(_casters[1].Address, now));
            Assert.NotNull(CasterSeatService.AbsentSeconds(_casters[2].Address, now));
            Assert.NotNull(CasterSeatService.AbsentSeconds(_casters[3].Address, now));
            Assert.Null(CasterSeatService.AbsentSeconds(_casters[4].Address, now));
            Assert.False(CasterSeatService.PresentForAbsence(false, long.MaxValue, Tip));  // a floor not yet counted

            // The heal probe stays strict: a silenced member is not taken as casting.
            Assert.False(await CasterSeatService.IsCastingAsync(_casters[1].Ip));
        }

        // ── §10.10: the resume statement ────────────────────────────────────────────────────────────────────────

        [Fact]
        public void TheResume_LiftsTheFloorOnly_OnASyncedNode_WithTheStatement()
        {
            using var state = new SigningRecordState();
            using var restart = new RestartState();
            using var gate = new V2Gate(1);
            Globals.SigningRecordBlocks = 600;
            var tip = HexBlock(Tip);
            StartWithStoredTip(tip);

            Assert.Contains("not synced", SigningRecord.ResumeAfterRestart(SigningRecord.ResumeStatementPhrase).Message);
            SyncedAtTheTip();
            foreach (var wrong in new string?[] { null, "", "yes", "not-restored", "NOT-RESTORED-OR-COPIED" })
                Assert.False(SigningRecord.ResumeAfterRestart(wrong).Resumed);
            Assert.Contains("restart floor", SigningRecord.Refusal(H));
            Assert.True(SigningRecord.ResumeAfterRestart(SigningRecord.ResumeStatementPhrase).Resumed);
            Assert.Null(SigningRecord.Refusal(H));
            Assert.Contains("no restart floor", SigningRecord.ResumeAfterRestart(SigningRecord.ResumeStatementPhrase).Message);

            // A node that started with no record: the statement lifts the floor, never the missing-record silence.
            Globals.LastBlock = new Block { Height = -1 };
            Globals.IsChainSynced = false;
            Restart(withoutConfig: true);
            Globals.LastBlock = tip;
            SyncedAtTheTip();
            var (resumed, message) = SigningRecord.ResumeAfterRestart(SigningRecord.ResumeStatementPhrase);
            Assert.True(resumed);
            Assert.Contains("still signs nothing", message);
            Assert.Contains("silenced through", SigningRecord.Refusal(H));
            Assert.Equal(Tip + 600, SigningRecord.SilencedThrough());

            // Nor an operator's clear.
            SigningRecord.ResetForTests();
            StartWithStoredTip(tip);
            SyncedAtTheTip();
            AttestationGuard.ClearForOperatorReset();
            Assert.True(SigningRecord.ResumeAfterRestart(SigningRecord.ResumeStatementPhrase).Resumed);
            Assert.Contains("operator cleared", SigningRecord.Refusal(H));
        }

        // ── §6: the chain epoch the floor was counted in ────────────────────────────────────────────────────────

        [Fact]
        public void AfterAnEpochIsAdded_HeightsBelowItStayFloored_AndItsHeightsSign_UntilTheNodeSignsThereAndRestarts()
        {
            using var state = new SigningRecordState();
            using var restart = new RestartState();
            using var gate = new V2Gate(1);
            Globals.SigningRecordBlocks = 600;
            var e = Tip + 5;                                                            // the stall moves to a new epoch from E
            Globals.ChainEpochList = ChainEpochs.Parse($"{e}:1");
            StartWithStoredTip(HexBlock(Tip));
            SyncedAtTheTip();
            Assert.Contains("restart floor", SigningRecord.Refusal(e - 1));
            Assert.Null(SigningRecord.Refusal(e));
            Assert.Null(SigningRecord.Refusal(Tip + 13));

            // The node signs in the new epoch and restarts: the floor is counted inside it, as usual.
            StartWithStoredTip(HexBlock(e + 3));
            SyncedAtTheTip();
            Assert.Contains($"restart floor through height {e + 16}", SigningRecord.Refusal(e + 4));

            // A missing-record silence is set aside the same way, for heights in a later epoch only.
            Globals.ChainEpochList = Array.Empty<ChainEpochs.Entry>();
            Globals.LastBlock = new Block { Height = -1 };
            Globals.IsChainSynced = false;
            Restart(withoutConfig: true);
            Globals.LastBlock = HexBlock(Tip);
            SyncedAtTheTip();
            Assert.True(SigningRecord.ResumeAfterRestart(SigningRecord.ResumeStatementPhrase).Resumed);
            Assert.Contains("silenced through", SigningRecord.Refusal(Tip + 1));
            Globals.ChainEpochList = ChainEpochs.Parse($"{Tip + 7}:1");
            Assert.Contains("silenced through", SigningRecord.Refusal(Tip + 6));
            Assert.Null(SigningRecord.Refusal(Tip + 7));
            // An election record names no epoch: the silence still holds it.
            Assert.Contains("silenced through", SigningRecord.ElectionRefusal(Tip + 6, Tip + 7, Tip + 6));

            // The operator clears the guard at the same tip: its silence is no longer long enough to need a new height, but it
            // now holds in every epoch.
            var stored = SigningRecord.SilencedThrough();
            Assert.Equal(stored, SigningRecord.Silence(stored, "the operator cleared the attestation guard"));
            Assert.Contains("silenced through", SigningRecord.Refusal(Tip + 7));
        }

        /// <summary>
        /// Health reports only what still holds back the next block: once the next height is in a later chain epoch than the
        /// one a floor was counted in, the floor is not reported, so electors don't pass over a node that can sign.
        /// </summary>
        [Fact]
        public void TheReportedSilence_IsOnlyWhatHoldsTheNextBlock_AcrossAnEpoch()
        {
            using var state = new SigningRecordState();
            using var restart = new RestartState();
            using var gate = new V2Gate(1);
            StartWithStoredTip(HexBlock(Tip));
            SyncedAtTheTip();
            Assert.Equal(Tip + 13, SigningRecord.SilencedThroughReported());
            Globals.ChainEpochList = ChainEpochs.Parse($"{Tip + 1}:1");
            Assert.Equal(0, SigningRecord.SilencedThroughReported());
            Assert.Null(SigningRecord.Refusal(Tip + 1));
        }
    }
}
