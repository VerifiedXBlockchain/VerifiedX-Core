using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using LiteDB;
using Microsoft.AspNetCore.Mvc;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Controllers;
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
    /// What a transaction, a request, a peer or every block makes this node ask of an earlier block is often its hash alone.
    /// Each such look-up reads the hash and not the block's transactions, and answers as it did when it read the whole block:
    /// also where the block is not held, and where its stored hash is empty, missing or no text.
    /// </summary>
    [Collection("DbContextSequential")]
    public class BlockHashLookUpTests : IDisposable
    {
        private const long At = 50;
        private const long Tip = 60;
        private const string Held = "a-full-block";
        private const string Other = "another-block";

        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly Block _priorLastBlock = Globals.LastBlock;
        private readonly bool _priorTestNet = Globals.IsTestNet;
        private readonly bool _priorSynced = Globals.IsChainSynced;
        private readonly string? _priorValidator = Globals.ValidatorAddress;
        private readonly (long, long, long, long) _priorHeights = (Globals.FinalityEnforceHeight, Globals.EvidenceRecordHeight, Globals.SlashBurnHeight, Globals.VreeActivationHeight);
        private readonly List<CheckpointPin> _priorPins = Globals.CheckpointPins;
        private readonly List<PinnedCheckpoint> _priorPinned = Globals.PinnedCheckpoints;
        private readonly Func<Block, bool> _priorCertificate = BaseSignerSetPolicy.HasValidV2Certificate;
        private readonly List<string> _seeds = new();

        public BlockHashLookUpTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"hash_look_ups_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            Globals.IsTestNet = false;
            StateWriteContext.Clear();
            DbContext.Initialize();
            Globals.FinalityEnforceHeight = 1;
            Globals.EvidenceRecordHeight = 1;
            Globals.CheckpointPins = new List<CheckpointPin>();
            Globals.PinnedCheckpoints = new List<PinnedCheckpoint>();
            ConsensusMessageFormatter.UseGenesisForTests("genesis");
            // Stalled for a bootstrap: synced, with an old tip.
            Globals.IsChainSynced = true;
            Globals.LastBlock = new Block { Height = Tip, Hash = "the-tip", Timestamp = TimeUtil.GetTime() - 1_000_000, Transactions = new List<Transaction>() };
            Store(At, Held);
            BaseSignerSetPolicy.ForgetCertifiedAbove();
            BaseSignerSetPolicy.ForgetEjections();
        }

        public void Dispose()
        {
            foreach (var seed in _seeds) Globals.BootstrapCasterAddresses.Remove(seed);
            BaseSignerSetPolicy.HasValidV2Certificate = _priorCertificate;
            BaseSignerSetPolicy.ForgetCertifiedAbove();
            BaseSignerSetPolicy.ForgetEjections();
            ConsensusMessageFormatter.ForgetGenesisForTests();
            Globals.CheckpointPins = _priorPins;
            Globals.PinnedCheckpoints = _priorPinned;
            (Globals.FinalityEnforceHeight, Globals.EvidenceRecordHeight, Globals.SlashBurnHeight, Globals.VreeActivationHeight) = _priorHeights;
            CasterMembershipStore.InvalidateCache();
            VreeElection.ClearCachesForTests();
            Globals.ValidatorAddress = _priorValidator;
            Globals.IsChainSynced = _priorSynced;
            Globals.IsTestNet = _priorTestNet;
            Globals.LastBlock = _priorLastBlock;
            try { DbContext.CloseDB(); } catch { }
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        /// <summary>A block with 2,000 transactions, stored in the place of any other at its height.</summary>
        private static void Store(long height, string hash)
        {
            BlockchainData.GetBlocks().DeleteMany(b => b.Height == height);
            BlockchainData.GetBlocks().Insert(new Block
            {
                Height = height, Hash = hash, Validator = "its-producer", ChainRefId = "c", Transactions = Enumerable.Range(0, 2_000)
                    .Select(i => new Transaction { Hash = $"t{i}", FromAddress = "a", ToAddress = "b", Amount = 1, Data = new string('x', 500) }).ToList(),
            });
        }

        /// <summary>The block's row with another value as its hash; "none" takes the block away.</summary>
        private static void Damage(string how)
        {
            Store(At, Held);
            if (how == "none") { BlockchainData.GetBlocks().DeleteMany(b => b.Height == At); return; }
            var blocks = DbContext.DB.GetCollection(DbContext.RSRV_BLOCKS);
            var row = blocks.FindOne(DbQuery.EQ("Height", At));
            row["Hash"] = how switch { "held" => Held, "other" => Other, "empty" => "", "missing" => BsonValue.Null, _ => new BsonValue(610) };
            Assert.True(blocks.Update(row));
        }

        private static Block Next(string? prevHash) => new()
        {
            Height = At + 1, PrevHash = prevHash!, Hash = Guid.NewGuid().ToString("N"), Version = BlockVersionUtility.GetBlockVersion(At + 1),
            Timestamp = TimeUtil.GetTime(), Transactions = new List<Transaction>(),
        };

        private (PrivateKey Key, string Pub, string Address) Seed()
        {
            var key = TestKeys.New();
            var pub = "04" + Convert.ToHexString(key.publicKey().toString()).ToLowerInvariant();
            var address = AccountData.GetHumanAddress(pub);
            Globals.BootstrapCasterAddresses.Add(address);
            _seeds.Add(address);
            return (key, pub, address);
        }

        /// <summary>A static member of the node that only its own class calls.</summary>
        private static object? Private(Type type, string name, params object?[] args)
        {
            try { return type.GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, args); }
            catch (TargetInvocationException ex) when (ex.InnerException != null) { throw ex.InnerException; }
        }

        /// <summary>Each look-up, set up for the block at <see cref="At"/>: what it answers, as text.</summary>
        private Func<string?> LookUp(string name)
        {
            switch (name)
            {
                case "the block a bridge lock was mined in":
                    VBTCBridgeLockState.GetCollection().Insert(new VBTCBridgeLockState { LockId = "lock", LockBlockHeight = At });
                    return () => BaseMintV6.LockBlock("lock") is { } block ? $"{block.Height} {block.Hash}" : null;
                case "a release's pin below a new block":
                    Globals.CheckpointPins = new List<CheckpointPin> { new(At, Held) };
                    return () => Finality.PinnedChainRefusal(new Block { Height = Tip + 1, Hash = "new", PrevHash = "the-tip" }) is { } why ? why[(why.IndexOf(", not ", StringComparison.Ordinal) + 2)..why.IndexOf(": ", StringComparison.Ordinal)] : null;
                case "a pinned checkpoint above a rollback":
                    Finality.NoteFinal(At + 5, "final");
                    Globals.PinnedCheckpoints = new List<PinnedCheckpoint> { new(At, Held, 1, 2) };
                    return () => Finality.RollbackRefusal(At - 5) == null ? "goes back" : "stays";
                case "a kept notice of a key":
                    var kept = DbContext.DB_Settings.GetCollection<SeatNotices.ReachedKeyNotice>("rsrv_seat_key_notices");
                    kept.Upsert(new SeatNotices.ReachedKeyNotice { Id = "n", Height = At, Kind = "k", Address = "a", At = 1, BlockHash = Held });
                    return () => SeatNotices.Events(0, Tip).Any(e => e.Kind == "k") ? "given" : "left out";
                case "keeping a notice of a key":
                    var written = DbContext.DB_Settings.GetCollection<SeatNotices.ReachedKeyNotice>("rsrv_seat_key_notices");
                    return () =>
                    {
                        written.DeleteAll();
                        Private(typeof(SeatNotices), "KeepReached", new SeatNotices.SeatEvent(At, "k", "a", 1));
                        return written.FindAll().SingleOrDefault() is { } row ? $"kept with '{row.BlockHash}'" : "not kept";
                    };
                case "the block a snapshot was taken at":
                    return () => StateSnapshotService.VerifySlotAnchor(new SnapshotManifest { SlotId = 1, Height = At, BlockHash = Held }) ? "matches" : "does not";
                case "the parent of a block a peer sent":
                    return () => InputValidationHelper.ValidateBlockHeaders(Next(Held), "10.0.0.1").IsParentHashMismatch ? "not here" : "here";
                case "the parent of a block whose slashing digest is read":
                    return () => SlashDigest.ForBlock(Next(Held)) == null ? "not here" : "here";
                case "the parent of a block whose committee is named":
                    return () => MembershipChain.TryCommitteeField(Next(Held), out _) ? "here" : "not here";
                case "the parent of a block that carries an election":
                    Globals.VreeActivationHeight = 1;
                    DbContext.DB_Config.GetCollection<CasterMembershipRecord>("rsrv_caster_membership").Upsert(3L, new CasterMembershipRecord { RecordSeq = 3, RecordHash = "the-record-before", Casters = new List<CasterInfo>() });
                    CasterMembershipStore.InvalidateCache();
                    return () =>
                    {
                        // Made up and signed by nobody: refused as such only once the block's parent is known to be this chain's.
                        var block = Next(Held);
                        block.MembershipRecord = new CasterMembershipRecord { RecordSeq = 4, EffectiveFromHeight = At + 1, PrevRecordHash = "another", ChangeType = VreeElection.EmergencyElectionChangeType, Casters = new List<CasterInfo>() };
                        block.MembershipRecord.RecordHash = CasterMembershipStore.ComputeRecordHash(block.MembershipRecord);
                        return VreeElection.JudgeCarried(block).ToString();
                    };
                case "the hash a node asks for":
                    return () => (string)((OkObjectResult)new ValidatorController().GetBlockHash(At).Result!).Value!;
                case "the hash fork detection compares":
                    return () => (string?)Private(typeof(ForkDetectionService), "LocalHashAt", At);
                case "a seed's notice of the tip it stands at":
                    var (seed, me) = (Seed(), Seed());
                    Globals.ValidatorAddress = me.Address;
                    AccountData.GetAccounts().InsertSafe(new Account { Address = me.Address, PublicKey = me.Pub, PrivateKey = "0" + me.Key.secret.ToString("x"), IsValidating = true });
                    var now = TimeUtil.GetTime();
                    var notice = new BootstrapAgreementNotice
                    {
                        SeedAddress = seed.Address, Height = At, TipHash = Held, Timestamp = now,
                        Signature = VerifiedXCore.Services.SignatureService.CreateSignature($"BOOTSTRAP|{seed.Address}|{At}|{Held}|{now}", seed.Key, seed.Pub),
                    };
                    return () => BootstrapCoordinationService.HandleAgreeRequest(notice) is { } answer ? $"agreed at {answer.Height} {answer.TipHash}" : "not agreed";
                default: throw new ArgumentOutOfRangeException(nameof(name), name, null);
            }
        }

        private const string Throws = "throws";

        /// <summary>
        /// What each answers for the block held, another block there, one whose stored hash is empty, missing or a number, and none:
        /// as they answered when the whole block was read.
        /// </summary>
        public static IEnumerable<object?[]> Answers() => new[]
        {
            new object?[] { "the block a bridge lock was mined in", $"{At} {Held}", $"{At} {Other}", null, null, Throws, null },
            new object?[] { "a release's pin below a new block", null, $"not {Other}", "not ", "not (not held)", Throws, "not (not held)" },
            new object?[] { "a pinned checkpoint above a rollback", "stays", "goes back", "goes back", "stays", Throws, "stays" },
            new object?[] { "a kept notice of a key", "given", "left out", "left out", "left out", "left out", "left out" },
            new object?[] { "keeping a notice of a key", $"kept with '{Held}'", $"kept with '{Other}'", "kept with ''", "kept with ''", "not kept", "kept with ''" },
            new object?[] { "the block a snapshot was taken at", "matches", "does not", "does not", "does not", "does not", "does not" },
            new object?[] { "the parent of a block a peer sent", "here", "not here", "not here", "not here", "not here", "not here" },
            new object?[] { "the parent of a block whose slashing digest is read", "here", "not here", "not here", "not here", Throws, "not here" },
            new object?[] { "the parent of a block whose committee is named", "here", "not here", "not here", "not here", Throws, "not here" },
            new object?[] { "the parent of a block that carries an election", "Invalid", "CannotJudge", "CannotJudge", "CannotJudge", Throws, "CannotJudge" },
            new object?[] { "the hash a node asks for", Named(Held), Named(Other), "0", "0", "0", "0" },
            new object?[] { "the hash fork detection compares", Held, Other, "", null, Throws, null },
            new object?[] { "a seed's notice of the tip it stands at", $"agreed at {At} {Held}", "not agreed", "not agreed", "not agreed", Throws, "not agreed" },
        };

        private static string Named(string hash) => $"{{\"Hash\":\"{hash}\",\"Validator\":\"its-producer\",\"Height\":{At},\"Committed\":true}}";

        [Theory]
        [MemberData(nameof(Answers))]
        public void ALookUpOfABlocksHash_ReadsNoWholeBlock_AndAnswersAsTheWholeBlockDid(string name, string? held, string? other, string? empty, string? missing, string? number, string? none)
        {
            var ask = LookUp(name);
            string? Asked(string how)
            {
                Damage(how);
                try { return ask(); } catch (Exception ex) when (ex is not Xunit.Sdk.XunitException) { return Throws; }
            }
            foreach (var (how, expected) in new[] { ("held", held), ("other", other), ("empty", empty), ("missing", missing), ("number", number), ("none", none) })
                Assert.Equal((how, expected), (how, Asked(how)));

            Damage("held");
            var before = BlockchainData.WholeBlockReadsForTests;
            for (var i = 0; i < 3; i++) Assert.Equal(held, ask());
            Assert.Equal(before, BlockchainData.WholeBlockReadsForTests);
        }

        /// <summary>A block of another chain at a height this node is past, as any peer may send one: only the hash is compared.</summary>
        [Fact]
        public async Task ABlockOfAnotherChainFromAPeer_ReadsNoWholeBlock()
        {
            var sent = Newtonsoft.Json.JsonConvert.SerializeObject(new Block { Height = At, Hash = Other, ChainRefId = "another chain", Transactions = new List<Transaction>() });
            var before = BlockchainData.WholeBlockReadsForTests;
            await NodeDataProcessor.ProcessData("blk", sent, "10.0.0.1");
            Assert.Equal(before, BlockchainData.WholeBlockReadsForTests);
        }

        /// <summary>
        /// A block is checked against the one before it by that one's mix, for which the block is read. One that names another block
        /// before it, as anybody may send, is told apart by the hash alone.
        /// </summary>
        [Fact]
        public void ABlockThatNamesAnotherBeforeIt_ReadsNoWholeBlock()
        {
            var stored = BlockchainData.GetBlockByHeight(At)!;
            stored.VrfMix = "its-mix";
            BlockchainData.GetBlocks().DeleteMany(b => b.Height == At);
            BlockchainData.GetBlocks().Insert(stored);
            Assert.Equal((Held, "its-mix"), (BlockVrf.PreviousOf(Next(Held))!.Hash, BlockVrf.PreviousOf(Next(Held))!.VrfMix));

            var before = BlockchainData.WholeBlockReadsForTests;
            Assert.Null(BlockVrf.PreviousOf(Next(Other)));
            Assert.Null(BlockVrf.PreviousOf(Next("")));
            Assert.Null(BlockVrf.PreviousOf(Next(null)));
            foreach (var how in new[] { "other", "empty", "missing", "none" })
            {
                Damage(how);
                Assert.Null(BlockVrf.PreviousOf(Next(Held)));
            }
            Assert.Equal(before, BlockchainData.WholeBlockReadsForTests);
        }

        /// <summary>
        /// The Base signer list keeps what it scanned by a block's hash. Asked again it reads the hash alone and gives what it kept;
        /// another block at that height is scanned anew.
        /// </summary>
        [Fact]
        public void WhatTheBaseListKeepsByABlocksHash_IsFoundWithoutTheBlock_AndNotForAnotherBlock()
        {
            Globals.SlashBurnHeight = 10;
            var key = TestKeys.New();
            var pub = "04" + Convert.ToHexString(key.publicKey().toString()).ToLowerInvariant();
            var address = AccountData.GetHumanAddress(pub);
            var own = BaseSignerSetPolicy.BaseAddressOf(pub).ToLowerInvariant();
            void Slashing(string hash, string publicKey)
            {
                Store(At, hash);
                var block = BlockchainData.GetBlocks().FindOne(b => b.Height == At);
                block.Transactions = block.Transactions.Append(new Transaction
                {
                    TransactionType = TransactionType.VBTC_V2_VALIDATOR_REGISTER, FromAddress = address, ToAddress = address, Hash = "reg",
                    Data = Newtonsoft.Json.JsonConvert.SerializeObject(new { ValidatorAddress = address, IPAddress = "10.0.0.1", FrostPublicKey = publicKey, IsS3C = false }),
                }).ToList();
                BlockchainData.GetBlocks().DeleteMany(b => b.Height == At);
                BlockchainData.GetBlocks().Insert(block);
                VBTCValidatorRegistry.InvalidateCache();
            }
            long Reads(Action ask) { var before = BlockchainData.WholeBlockReadsForTests; ask(); return BlockchainData.WholeBlockReadsForTests - before; }

            Slashing(Held, pub);
            Assert.Equal(own, BaseSignerSetPolicy.SlashedBaseAddressOf(address, At));
            Assert.Equal(0, Reads(() => Assert.Equal(own, BaseSignerSetPolicy.SlashedBaseAddressOf(address, At))));
            BaseSignerSetPolicy.LiveForRemovalAt(At);
            Assert.Equal(0, Reads(() => BaseSignerSetPolicy.LiveForRemovalAt(At)));
            BaseSignerSetPolicy.EjectionsAt(At);
            var scans = BaseSignerSetPolicy.EjectionScans;
            Assert.Equal(0, Reads(() => BaseSignerSetPolicy.EjectionsAt(At)));
            Assert.Equal(scans, BaseSignerSetPolicy.EjectionScans);
            BaseSignerSetPolicy.ForEpoch(At, Array.Empty<string>());
            Assert.Equal(0, Reads(() => Assert.NotNull(BaseSignerSetPolicy.ForEpoch(At, Array.Empty<string>()))));

            // Another block there, whose registration gives a key that is not the address's own: nothing kept answers for it.
            Slashing(Other, "04" + Convert.ToHexString(TestKeys.New().publicKey().toString()).ToLowerInvariant());
            Assert.Equal("", BaseSignerSetPolicy.SlashedBaseAddressOf(address, At));
            BaseSignerSetPolicy.EjectionsAt(At);
            Assert.Equal(scans + 1, BaseSignerSetPolicy.EjectionScans);

            // No block, or one with no hash: no plan and no address, and a scan each time, since nothing can be kept for it.
            foreach (var how in new[] { "none", "missing", "empty" })
            {
                Damage(how);
                Assert.Equal("", BaseSignerSetPolicy.SlashedBaseAddressOf(address, At));
                Assert.Null(BaseSignerSetPolicy.ForEpoch(At, Array.Empty<string>()));
                scans = BaseSignerSetPolicy.EjectionScans;
                BaseSignerSetPolicy.EjectionsAt(At);
                BaseSignerSetPolicy.EjectionsAt(At);
                Assert.Equal(scans + 2, BaseSignerSetPolicy.EjectionScans);
            }
        }
    }
}
